using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WinQemu.Core.Configuration;
using WinQemu.Core.Diagnostics;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Qemu.CommandBuilder;
using WinQemu.Qemu.GuestAgent;
using WinQemu.Qemu.Qmp;

namespace WinQemu.Qemu.Processes;

public sealed record VmHostResourceMetrics(
    int ProcessId,
    double HostCpuUsagePercent,
    long HostWorkingSetBytes,
    int ConfiguredGuestMemoryMiB,
    TimeSpan Uptime);

public sealed class ManagedVmSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly LogRotator _logRotator;
    private readonly StringBuilder _stderrBuffer = new();
    private readonly StringBuilder _serialBuffer = new();
    private readonly Lock _serialLock = new();
    private readonly CancellationTokenSource _sessionCts = new();
    private VmExclusiveLockHandle? _lockHandle;
    private IAsyncDisposable? _companionResource;
    private TcpClient? _serialClient;
    private NetworkStream? _serialStream;
    private TimeSpan _lastCpuTime;
    private DateTimeOffset _lastSampleTimeUtc;
    private VmHostResourceMetrics? _lastSampledMetrics;
    private int _disposeStarted;

    public ManagedVmSession(
        VirtualMachine vm,
        QemuLaunchSpec launchSpec,
        Process process,
        QmpClient qmpClient,
        LogRotator logRotator,
        VmExclusiveLockHandle? lockHandle = null,
        IAsyncDisposable? companionResource = null)
    {
        Vm = vm;
        LaunchSpec = launchSpec;
        _process = process;
        Qmp = qmpClient;
        _logRotator = logRotator;
        _lockHandle = lockHandle;
        _companionResource = companionResource;
        StateMachine = new VmStateMachine(vm.Identity.Id, VmState.Starting);
        StartedAtUtc = DateTimeOffset.UtcNow;
        _lastSampleTimeUtc = StartedAtUtc;

        if (launchSpec.Endpoints.GuestAgentPort is > 0)
        {
            GuestAgent = new QgaClient(launchSpec.Endpoints.GuestAgentPort.Value);
        }
    }

    public VirtualMachine Vm { get; }
    public QemuLaunchSpec LaunchSpec { get; }
    public QmpClient Qmp { get; }
    public QgaClient? GuestAgent { get; }
    public VmStateMachine StateMachine { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public int ProcessId => _process.Id;
    public string ActiveAccelerator => LaunchSpec.ActiveAccelerator;
    public ErrorRemediation? LastRemediation { get; private set; }
    public VmHostResourceMetrics LastSampledMetrics => _lastSampledMetrics ?? SampleHostMetrics();
    public string? VncPassword { get; internal set; }
    public bool IsSerialConnected { get; private set; }
    internal int? AdoptedSwtpmPid { get; set; }
    internal DateTimeOffset? AdoptedSwtpmStartTimeUtc { get; set; }
    internal bool StartupHandshakeCompleted { get; set; }
    internal event Action<ManagedVmSession>? ProcessExitedTerminal;
    private bool _keepCompanionsOnDispose;

    public void PreserveLockFileForKeepRunningOnExit()
    {
        _keepCompanionsOnDispose = true;
        if (_lockHandle is not null)
        {
            _lockHandle.DeleteFileOnDispose = false;
            _lockHandle.Dispose();
            _lockHandle = null;
        }
    }

    /// <summary>
    /// Kills a swtpm process only after verifying the pid still belongs to a
    /// swtpm instance -- a recycled pid must never be killed.
    /// </summary>
    internal static bool IsSwtpmProcess(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
        {
            return false;
        }

        try
        {
            using var candidate = Process.GetProcessById(pid);
            return !candidate.HasExited &&
                   string.Equals(candidate.ProcessName, "swtpm", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillSwtpmProcess(int pid, DateTimeOffset? startTimeUtc)
    {
        // A legacy PID-only record is not identity proof: a recycled PID must
        // never be killed.
        if (startTimeUtc is null ||
            !VmLockManager.IsProcessAliveWithStartTime(pid, startTimeUtc) ||
            !IsSwtpmProcess(pid))
        {
            return;
        }

        try
        {
            using var adopted = Process.GetProcessById(pid);
            adopted.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    public event EventHandler<string>? SerialOutputReceived;
    public event EventHandler<string>? LogLineAppended;

    internal void AttachProcessStreamsAndEvents()
    {
        _process.EnableRaisingEvents = true;
        _process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                AppendLog("STDOUT", e.Data);
            }
        };
        _process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                lock (_stderrBuffer)
                {
                    if (_stderrBuffer.Length < 16384)
                    {
                        _stderrBuffer.AppendLine(e.Data);
                    }
                }
                AppendLog("STDERR", e.Data);
            }
        };
        _process.Exited += (_, _) => OnProcessExited();

        try { _process.BeginOutputReadLine(); } catch { }
        try { _process.BeginErrorReadLine(); } catch { }

        Qmp.EventReceived += OnQmpEventReceived;
        Qmp.Disconnected += OnQmpDisconnected;
        Qmp.RawTrafficLogged += (_, line) => AppendLog("QMP", line);

        if (LaunchSpec.Endpoints.SerialPort is > 0)
        {
            _ = Task.Run(() => ConnectSerialConsoleLoopAsync(LaunchSpec.Endpoints.SerialPort.Value, _sessionCts.Token));
        }
    }

    public void AppendLog(string category, string message)
    {
        try
        {
            _logRotator.AppendLine(category, message);
        }
        catch
        {
        }

        try
        {
            var redacted = LogRotator.RedactSecrets(message);
            LogLineAppended?.Invoke(this, $"[{category}] {redacted}");
        }
        catch
        {
        }
    }

    internal async Task DisposeSafelyAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { AppendLog("ERROR", $"Session dispose failed ({ex.GetType().Name}): {ex.Message}"); } catch { }
        }
    }

    private bool HasProcessExitedSafe()
    {
        try { return _process.HasExited; } catch { return true; }
    }

    public string GetRecentLogs(int maxLines = 300) => _logRotator.ReadRecentTail(maxLines);

    internal string CaptureRecentStderr()
    {
        lock (_stderrBuffer)
        {
            return _stderrBuffer.ToString();
        }
    }

    public string GetSerialConsoleHistory()
    {
        lock (_serialLock)
        {
            return _serialBuffer.ToString();
        }
    }

    public async Task<bool> SendSerialInputAsync(string text, CancellationToken cancellationToken = default)
    {
        var stream = _serialStream;
        if (string.IsNullOrEmpty(text) || stream is null || !IsSerialConnected)
        {
            return false;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public VmHostResourceMetrics SampleHostMetrics()
    {
        try
        {
            if (_process.HasExited)
            {
                var exitedMetrics = new VmHostResourceMetrics(0, 0, 0, Vm.Memory.MemoryMiB, TimeSpan.Zero);
                _lastSampledMetrics = exitedMetrics;
                return exitedMetrics;
            }

            var now = DateTimeOffset.UtcNow;
            var elapsedMs = (now - _lastSampleTimeUtc).TotalMilliseconds;
            if (elapsedMs < 750 && _lastSampledMetrics is not null)
            {
                return _lastSampledMetrics;
            }

            _process.Refresh();
            var cpuTime = _process.TotalProcessorTime;
            var cpuPercent = 0.0;

            if (elapsedMs > 50 && _lastCpuTime != TimeSpan.Zero)
            {
                var cpuDeltaMs = (cpuTime - _lastCpuTime).TotalMilliseconds;
                cpuPercent = Math.Clamp(
                    (cpuDeltaMs / (elapsedMs * Math.Max(1, Environment.ProcessorCount))) * 100.0,
                    0.0,
                    100.0);
            }

            _lastCpuTime = cpuTime;
            _lastSampleTimeUtc = now;

            var sampled = new VmHostResourceMetrics(
                ProcessId: _process.Id,
                HostCpuUsagePercent: Math.Round(cpuPercent, 1),
                HostWorkingSetBytes: _process.WorkingSet64,
                ConfiguredGuestMemoryMiB: Vm.Memory.MemoryMiB,
                Uptime: now - StartedAtUtc);
            _lastSampledMetrics = sampled;
            return sampled;
        }
        catch
        {
            return _lastSampledMetrics ?? new VmHostResourceMetrics(0, 0, 0, Vm.Memory.MemoryMiB, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Graceful guest shutdown (§41): tries QGA first if available, then QMP system_powerdown.
    /// Never kills power immediately.
    /// </summary>
    public async Task ShutDownGracefullyAsync(CancellationToken cancellationToken = default)
    {
        if (!StateMachine.IsActiveProcessState)
        {
            return;
        }

        var previousState = StateMachine.State;
        StateMachine.TransitionTo(VmState.ShuttingDown, "User requested graceful guest shutdown");
        AppendLog("LIFECYCLE", "Requesting graceful guest shutdown (QGA / ACPI system_powerdown).");

        var sentViaGuestAgent = false;
        try
        {
            if (GuestAgent is not null && await GuestAgent.PingAsync(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false))
            {
                sentViaGuestAgent = await GuestAgent.RequestShutdownAsync("powerdown", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            sentViaGuestAgent = false;
        }

        if (sentViaGuestAgent && await WaitForGuestStoppedAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var attemptedPowerdown = false;
        if (Qmp.IsConnected)
        {
            try
            {
                await Qmp.SystemPowerdownAsync(cancellationToken).ConfigureAwait(false);
                attemptedPowerdown = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppendLog("WARNING", $"QMP system_powerdown request failed ({ex.GetType().Name}): {ex.Message}");
            }
        }

        if ((sentViaGuestAgent || attemptedPowerdown) &&
            await WaitForGuestStoppedAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (HasProcessExitedSafe() || StateMachine.State == VmState.Stopped)
        {
            return;
        }

        var revertState = previousState is VmState.Paused or VmState.Suspended ? previousState : VmState.Running;
        try
        {
            if (StateMachine.State == VmState.ShuttingDown)
            {
                StateMachine.TransitionTo(revertState, "Guest did not shut down; VM left running");
            }
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", $"Could not restore VM state after failed shutdown ({ex.GetType().Name}): {ex.Message}");
        }

        throw new InvalidOperationException(
            $"Guest '{Vm.Identity.Name}' did not shut down after QGA and QMP powerdown attempts; VM was left running.");
    }

    private async Task<bool> WaitForGuestStoppedAsync(TimeSpan window, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + window;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A generic Crashed state is not proof that the process exited.
            if (HasProcessExitedSafe() || StateMachine.State == VmState.Stopped)
            {
                return true;
            }

            if (Qmp.IsConnected)
            {
                try
                {
                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    pollCts.CancelAfter(TimeSpan.FromSeconds(1));
                    var status = await Qmp.QueryStatusAsync(pollCts.Token).ConfigureAwait(false);
                    // "running: false" only means the CPUs are not runnable --
                    // a paused guest reports it too. Only an explicit shutdown
                    // status proves the guest is going away.
                    if (string.Equals(status.Status, "shutdown", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        return HasProcessExitedSafe() || StateMachine.State == VmState.Stopped;
    }

    /// <summary>
    /// Immediate power-off (§41): sends QMP quit and terminates the QEMU process if needed.
    /// </summary>
    public async Task ForceStopAsync(CancellationToken cancellationToken = default)
    {
        if (StateMachine.State is VmState.Stopped or VmState.Crashed)
        {
            if (HasProcessExitedSafe())
            {
                ReleaseSessionLockAndCompanion();
                return;
            }
        }

        try
        {
            if (StateMachine.State != VmState.Stopping)
            {
                StateMachine.TransitionTo(VmState.Stopping, "User requested force stop");
            }
        }
        catch (Exception ex)
        {
            AppendLog("WARNING", $"Could not transition to Stopping for force stop ({ex.GetType().Name}): {ex.Message}");
        }

        AppendLog("LIFECYCLE", "Executing force stop (QMP quit / process termination).");

        try
        {
            if (Qmp.IsConnected)
            {
                await Qmp.QuitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }

        if (!HasProcessExitedSafe())
        {
            try { _process.Kill(entireProcessTree: true); } catch { }

            try
            {
                using var killWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (!HasProcessExitedSafe())
        {
            AppendLog("ERROR", "QEMU process did not exit after force stop; VM lock and session retained.");
            throw new InvalidOperationException(
                $"QEMU process {ProcessId} for VM '{Vm.Identity.Name}' did not exit after force stop; the VM lock was retained and the session remains active.");
        }

        ReleaseSessionLockAndCompanion();
        if (StateMachine.State != VmState.Stopped)
        {
            try
            {
                StateMachine.TransitionTo(VmState.Stopped, "VM process stopped");
            }
            catch (Exception ex)
            {
                AppendLog("ERROR", $"Could not transition to Stopped after force stop ({ex.GetType().Name}): {ex.Message}");
            }
        }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await Qmp.PauseAsync(cancellationToken).ConfigureAwait(false);
        StateMachine.TransitionTo(VmState.Paused, "Paused via QMP");
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        await Qmp.ResumeAsync(cancellationToken).ConfigureAwait(false);
        StateMachine.TransitionTo(VmState.Running, "Resumed via QMP");
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await Qmp.SystemResetAsync(cancellationToken).ConfigureAwait(false);
        AppendLog("LIFECYCLE", "Guest reset triggered via QMP system_reset.");
    }

    private void OnQmpDisconnected(object? sender, Exception? ex)
    {
        try
        {
            AppendLog("ERROR", $"QMP disconnected: {ex?.Message ?? "connection closed"}");
            if (_sessionCts.IsCancellationRequested)
            {
                return;
            }

            if (!StartupHandshakeCompleted && StateMachine.State == VmState.Starting)
            {
                return;
            }

            if (StateMachine.State is VmState.Starting or VmState.Running or VmState.Paused)
            {
                try
                {
                    StateMachine.TransitionTo(VmState.Crashed, "QMP disconnected", ex?.Message);
                }
                catch (Exception transEx)
                {
                    AppendLog("ERROR", $"Could not mark VM crashed after QMP disconnect ({transEx.GetType().Name}): {transEx.Message}");
                }
            }
        }
        catch
        {
        }
    }

    private void OnQmpEventReceived(object? sender, QmpEventMessage e)
    {
        try
        {
            AppendLog("QMP-EVENT", e.EventName);

            // Events queued before a stop can be delivered after it; they must
            // not move a stopped/stopping/crashed VM back to a live state.
            var state = StateMachine.State;
            if (state is VmState.Stopping or VmState.Stopped or VmState.Crashed or VmState.Unavailable)
            {
                return;
            }

            switch (e.EventName.ToUpperInvariant())
            {
                case "STOP":
                    StateMachine.TransitionTo(VmState.Paused, "QMP STOP event");
                    break;
                case "RESUME":
                    StateMachine.TransitionTo(VmState.Running, "QMP RESUME event");
                    break;
                case "POWERDOWN":
                    StateMachine.TransitionTo(VmState.ShuttingDown, "QMP POWERDOWN event");
                    break;
                case "SHUTDOWN":
                    StateMachine.TransitionTo(VmState.Stopping, "QMP SHUTDOWN event");
                    break;
                case "GUEST_PANICKED":
                    StateMachine.TransitionTo(VmState.Crashed, "Guest kernel panic reported by QMP");
                    break;
            }
        }
        catch (Exception ex)
        {
            try { AppendLog("ERROR", $"QMP event handler failed ({ex.GetType().Name}): {ex.Message}"); } catch { }
        }
    }

    private void ReleaseSessionLockAndCompanion()
    {
        var handle = Interlocked.Exchange(ref _lockHandle, null);
        if (handle is not null)
        {
            try { handle.Dispose(); } catch { }
        }
        else
        {
            VmLockManager.ReleaseLockFile(Vm.DirectoryPath);
        }

        if (_keepCompanionsOnDispose)
        {
            // Keep-running close: QEMU stays alive, so its TPM emulator must
            // stay alive too (it is re-adopted on the next launch).
            return;
        }

        var companion = Interlocked.Exchange(ref _companionResource, null);
        if (companion is not null)
        {
            try { companion.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        else if (AdoptedSwtpmPid is int adoptedPid)
        {
            var adoptedStartTime = AdoptedSwtpmStartTimeUtc;
            AdoptedSwtpmPid = null;
            AdoptedSwtpmStartTimeUtc = null;
            var qemuPid = -1;
            try { qemuPid = _process.Id; } catch { }
            if (adoptedPid != qemuPid)
            {
                TryKillSwtpmProcess(adoptedPid, adoptedStartTime);
            }
        }
    }

    private void OnProcessExited()
    {
        try
        {
            ReleaseSessionLockAndCompanion();
            int exitCode = 0;
            try { exitCode = _process.ExitCode; } catch { }

            string stderrText;
            lock (_stderrBuffer)
            {
                stderrText = _stderrBuffer.ToString();
            }

            if (StateMachine.State == VmState.Crashed)
            {
                AppendLog("ERROR", $"QEMU process exited (code {exitCode}) after crash was already reported.");
            }
            else if (exitCode != 0 && StateMachine.State is not VmState.Stopping and not VmState.ShuttingDown)
            {
                LastRemediation = ErrorTranslator.Translate(stderrText, exitCode);
                StateMachine.TransitionTo(VmState.Crashed, $"QEMU exited with code {exitCode}", LastRemediation.UserFriendlyExplanation);
                AppendLog("ERROR", $"QEMU exited unexpectedly with code {exitCode}: {stderrText}");
            }
            else
            {
                StateMachine.TransitionTo(VmState.Stopped, $"QEMU exited cleanly (code {exitCode})");
                AppendLog("LIFECYCLE", $"QEMU process exited (code {exitCode}).");
            }
        }
        catch (Exception ex)
        {
            try { AppendLog("ERROR", $"Process-exit handling failed ({ex.GetType().Name}): {ex.Message}"); } catch { }
        }
        finally
        {
            try { ProcessExitedTerminal?.Invoke(this); } catch { }
        }
    }

    private async Task ConnectSerialConsoleLoopAsync(int port, CancellationToken cancellationToken)
    {
        // Start polling fast: QEMU socket chardevs do not replay output written
        // before a client connects, and a guest can emit its boot banner within
        // the first second. The pre-retry loop connected once at +150ms and
        // usually won that race; 50ms initial backoff preserves it.
        var backoffMs = 50;
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(2));
                await client.ConnectAsync(IPAddress.Loopback, port, attemptCts.Token).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _serialClient = client;
                _serialStream = client.GetStream();
                IsSerialConnected = true;
                backoffMs = 50;

                var buffer = new byte[2048];
                var stream = _serialStream;
                while (!cancellationToken.IsCancellationRequested && stream is not null)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    var chunk = Encoding.UTF8.GetString(buffer, 0, read);
                    lock (_serialLock)
                    {
                        if (_serialBuffer.Length > 256 * 1024)
                        {
                            _serialBuffer.Remove(0, 64 * 1024);
                        }
                        _serialBuffer.Append(chunk);
                    }

                    try
                    {
                        SerialOutputReceived?.Invoke(this, chunk);
                    }
                    catch
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }
            finally
            {
                IsSerialConnected = false;
                if (ReferenceEquals(_serialClient, client))
                {
                    _serialClient = null;
                    _serialStream = null;
                }

                try { client?.Dispose(); } catch { }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoffMs = Math.Min(backoffMs * 2, 2000);
        }

        IsSerialConnected = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 1)
        {
            return;
        }

        IsSerialConnected = false;
        try { await _sessionCts.CancelAsync().ConfigureAwait(false); } catch { }
        try { _serialClient?.Dispose(); } catch { }
        try { await Qmp.DisposeAsync().ConfigureAwait(false); } catch { }
        if (!_keepCompanionsOnDispose)
        {
            var companion = Interlocked.Exchange(ref _companionResource, null);
            if (companion is not null)
            {
                try { await companion.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            else if (AdoptedSwtpmPid is int adoptedPid)
            {
                var adoptedStartTime = AdoptedSwtpmStartTimeUtc;
                AdoptedSwtpmPid = null;
                AdoptedSwtpmStartTimeUtc = null;
                TryKillSwtpmProcess(adoptedPid, adoptedStartTime);
            }
        }

        var handle = Interlocked.Exchange(ref _lockHandle, null);
        if (handle is not null)
        {
            try { await handle.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        try { _logRotator.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
        try { _sessionCts.Dispose(); } catch { }
    }
}

public sealed class QemuProcessManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ManagedVmSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _startsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Task, byte> _pendingSessionDisposals = new();
    private readonly Lock _sessionsGate = new();
    private int _managerDisposed;

    private bool TryClaimStart(string vmId) => _startsInFlight.TryAdd(vmId, 0);

    private void ReleaseStart(string vmId) => _startsInFlight.TryRemove(vmId, out _);

    /// <summary>
    /// Publishes a session unless the manager was already disposed. The gate
    /// closes the start/dispose race: either the session is tracked and the
    /// disposal loop sees it, or this returns false and the caller cleans up.
    /// </summary>
    private bool TryTrackSession(ManagedVmSession session)
    {
        lock (_sessionsGate)
        {
            if (Volatile.Read(ref _managerDisposed) == 1)
            {
                return false;
            }

            session.ProcessExitedTerminal += OnSessionProcessExited;
            _sessions[session.Vm.Identity.Id] = session;
            return true;
        }
    }

    private void OnSessionProcessExited(ManagedVmSession session)
    {
        // Atomic key-and-value removal: a key-only TryRemove could delete a
        // replacement session published by a new start in between.
        _sessions.TryRemove(
            new KeyValuePair<string, ManagedVmSession>(session.Vm.Identity.Id, session));

        var disposal = session.DisposeSafelyAsync();
        _pendingSessionDisposals[disposal] = 0;
        _ = disposal.ContinueWith(
            completed => _pendingSessionDisposals.TryRemove(completed, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static bool HasExitedSafe(Process? process)
    {
        if (process is null)
        {
            return true;
        }

        try { return process.HasExited; } catch { return true; }
    }

    private static async Task WaitForSerialConnectedAsync(
        ManagedVmSession session,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!session.IsSerialConnected && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }

        if (!session.IsSerialConnected)
        {
            try
            {
                session.AppendLog("WARNING", "Serial console did not connect before guest start; continuing without pre-boot serial capture.");
            }
            catch
            {
            }
        }
    }

    private static void TryDeleteVncPasswordFile(QemuLaunchSpec launchSpec)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(launchSpec.VncPasswordFilePath))
            {
                File.Delete(launchSpec.VncPasswordFilePath);
            }
        }
        catch
        {
        }
    }

    public IReadOnlyCollection<ManagedVmSession> ActiveSessions =>
        _sessions.Values.Where(s => s.StateMachine.IsActiveProcessState).ToList();

    public ManagedVmSession? GetSession(string vmId) =>
        _sessions.GetValueOrDefault(vmId);

    public async Task<ManagedVmSession> StartVmAsync(
        VirtualMachine vm,
        QemuLaunchSpec launchSpec,
        TimeSpan? qmpConnectTimeout = null,
        CancellationToken cancellationToken = default,
        IAsyncDisposable? companionResource = null)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(launchSpec);

        if (!TryClaimStart(vm.Identity.Id))
        {
            if (companionResource is not null)
            {
                await companionResource.DisposeAsync().ConfigureAwait(false);
            }
            throw new InvalidOperationException($"Virtual machine '{vm.Identity.Name}' is already starting.");
        }

        try
        {
        if (_sessions.TryGetValue(vm.Identity.Id, out var existing) && existing.StateMachine.IsActiveProcessState)
        {
            if (companionResource is not null)
            {
                await companionResource.DisposeAsync().ConfigureAwait(false);
            }
            throw new InvalidOperationException($"Virtual machine '{vm.Identity.Name}' is already running.");
        }

        VmExclusiveLockHandle? lockHandle = null;
        LogRotator? logRotator = null;
        Process? proc = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(vm.DirectoryPath))
            {
                lockHandle = await VmLockManager.AcquireExclusiveLockAsync(vm.DirectoryPath, cancellationToken).ConfigureAwait(false);
            }

            var logPath = !string.IsNullOrWhiteSpace(vm.DirectoryPath)
                ? Path.Combine(VmDirectoryLayout.GetLogsDirectory(vm.DirectoryPath), "qemu-runtime.log")
                : Path.Combine(Path.GetTempPath(), $"winqemu-{vm.Identity.Id}.log");

            logRotator = new LogRotator(logPath);
            logRotator.AppendLine("COMMAND", launchSpec.FormattedCommandLine);

            var psi = new ProcessStartInfo
            {
                FileName = launchSpec.ExecutablePath,
                WorkingDirectory = launchSpec.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in launchSpec.ArgumentList)
            {
                psi.ArgumentList.Add(arg);
            }

            // QEMU reads the VNC password from this file during startup. It is
            // written here (never in Build, which also runs for previews) and
            // deleted in the outer finally below on every outcome.
            if (!string.IsNullOrWhiteSpace(launchSpec.VncPasswordFilePath) &&
                !string.IsNullOrWhiteSpace(launchSpec.VncPassword))
            {
                try
                {
                    var passwordDir = Path.GetDirectoryName(launchSpec.VncPasswordFilePath);
                    if (!string.IsNullOrWhiteSpace(passwordDir))
                    {
                        Directory.CreateDirectory(passwordDir);
                    }

                    File.WriteAllText(launchSpec.VncPasswordFilePath, launchSpec.VncPassword);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Could not write the VNC password secret file required by the generated QEMU command line: {ex.Message}", ex);
                }
            }

            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start QEMU process.");
        }
        catch
        {
            logRotator?.Dispose();
            if (lockHandle is not null)
            {
                await lockHandle.DisposeAsync().ConfigureAwait(false);
            }
            if (companionResource is not null)
            {
                await companionResource.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }

        var qmpClient = new QmpClient();
        var session = new ManagedVmSession(vm, launchSpec, proc, qmpClient, logRotator, lockHandle, companionResource);
        session.VncPassword = launchSpec.VncPassword;
        session.AttachProcessStreamsAndEvents();
        if (!TryTrackSession(session))
        {
            // The manager was disposed while this start was in flight: stop
            // what we just started instead of leaking an untracked session.
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            throw new ObjectDisposedException(nameof(QemuProcessManager));
        }

        try
        {
            if (lockHandle is not null)
            {
                DateTimeOffset startTimeUtc = DateTimeOffset.UtcNow;
                try { startTimeUtc = proc.StartTime.ToUniversalTime(); } catch { }
                DateTimeOffset? ownerStartTimeUtc = DateTimeOffset.UtcNow;
                try { ownerStartTimeUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime(); } catch { }
                int? swtpmPid = null;
                DateTimeOffset? swtpmStartTimeUtc = null;
                int? swtpmPort = launchSpec.Endpoints.TpmEmulatorPort;
                if (companionResource is not null)
                {
                    try
                    {
                        var companionType = companionResource.GetType();
                        if (companionType.GetProperty("SwtpmProcessId")?.GetValue(companionResource) is int companionPid)
                        {
                            swtpmPid = companionPid;
                            // Persist the start time so a recycled PID is never
                            // adopted or killed after a restart.
                            try
                            {
                                using var swtpmProcess = Process.GetProcessById(companionPid);
                                swtpmStartTimeUtc = swtpmProcess.StartTime.ToUniversalTime();
                            }
                            catch
                            {
                            }
                        }

                        if (swtpmPort is null &&
                            companionType.GetProperty("ActivePort")?.GetValue(companionResource) is int companionPort)
                        {
                            swtpmPort = companionPort;
                        }
                    }
                    catch
                    {
                    }
                }

                await lockHandle.WriteRecordAsync(
                    new VmProcessLockRecord
                    {
                        VmId = vm.Identity.Id,
                        ProcessId = proc.Id,
                        ProcessStartTimeUtc = startTimeUtc,
                        QmpPort = launchSpec.Endpoints.QmpPort,
                        QmpPipeName = launchSpec.Endpoints.QmpPipeName,
                        VncPort = launchSpec.Endpoints.VncPort,
                        SerialPort = launchSpec.Endpoints.SerialPort,
                        ActiveAccelerator = launchSpec.ActiveAccelerator,
                        OwnerPid = Environment.ProcessId,
                        OwnerStartTimeUtc = ownerStartTimeUtc,
                        SwtpmPid = swtpmPid,
                        SwtpmStartTimeUtc = swtpmStartTimeUtc,
                        SwtpmPort = swtpmPort
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            var qmpPipeName = launchSpec.Endpoints.QmpPipeName;
            if (!string.IsNullOrWhiteSpace(qmpPipeName))
            {
                await qmpClient.ConnectNamedPipeAsync(
                    qmpPipeName,
                    qmpConnectTimeout ?? TimeSpan.FromSeconds(12),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await qmpClient.ConnectTcpLoopbackAsync(
                    launchSpec.Endpoints.QmpPort,
                    qmpConnectTimeout ?? TimeSpan.FromSeconds(12),
                    cancellationToken).ConfigureAwait(false);
            }

            var status = await qmpClient.QueryStatusAsync(cancellationToken).ConfigureAwait(false);
            if (launchSpec.StartsPausedForSerialAttach &&
                string.Equals(status.Status, "prelaunch", StringComparison.OrdinalIgnoreCase))
            {
                // Guest is paused before its first instruction (-S). Attach the
                // serial console first -- QEMU socket chardevs drop output
                // written before a client connects, and fast-booting guests
                // emit their banner within the first second -- then continue
                // the guest. (The VNC password is already configured via the
                // builder's secret object; see QemuCommandBuilder.)
                await WaitForSerialConnectedAsync(session, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                await qmpClient.ExecuteAsync("cont", null, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                try
                {
                    status = await qmpClient.QueryStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // cont succeeded; never fall back to the stale prelaunch
                    // reply (it would map to Paused and overwrite the RESUME
                    // event's Running state).
                    status = null;
                }
            }

            session.StartupHandshakeCompleted = true;
            var effectiveStatus = status?.Status ?? "running";
            var mappedState = session.StateMachine.MapQmpRunState(effectiveStatus);
            if (mappedState == VmState.Starting)
            {
                mappedState = VmState.Running;
            }

            session.StateMachine.TransitionTo(
                mappedState,
                $"QMP connected ({effectiveStatus})");

            return session;
        }
        catch (Exception ex)
        {
            int? exitCode = null;
            try
            {
                if (HasExitedSafe(proc))
                {
                    try { exitCode = proc!.ExitCode; } catch { }
                }
                else
                {
                    try { proc!.Kill(entireProcessTree: true); } catch { }
                    try
                    {
                        using var killWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await proc!.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    try { if (HasExitedSafe(proc)) exitCode = proc!.ExitCode; } catch { }
                }
            }
            catch
            {
            }

            var capturedStderr = session.CaptureRecentStderr();
            var failureContext = string.IsNullOrWhiteSpace(capturedStderr)
                ? ex.Message
                : $"{capturedStderr}\n{ex.Message}";
            var remediation = ErrorTranslator.Translate(failureContext, exitCode);
            try
            {
                session.StateMachine.TransitionTo(VmState.Crashed, "Failed during startup/QMP handshake", remediation.UserFriendlyExplanation);
            }
            catch (Exception transEx)
            {
                session.AppendLog("ERROR", $"Could not mark session crashed after failed start ({transEx.GetType().Name}): {transEx.Message}");
            }

            if (HasExitedSafe(proc))
            {
                _sessions.TryRemove(
                    new KeyValuePair<string, ManagedVmSession>(vm.Identity.Id, session));

                try { await session.DisposeSafelyAsync().ConfigureAwait(false); } catch { }
            }
            else
            {
                session.AppendLog("ERROR", "Startup failed but QEMU process is still alive; session and VM lock retained.");
            }

            if (!string.IsNullOrWhiteSpace(capturedStderr))
            {
                // Surface QEMU's own diagnostic with the failure: the bare QMP
                // exception ("stream closed") does not say why QEMU exited.
                throw new InvalidOperationException(
                    $"{ex.Message}{Environment.NewLine}QEMU output: {capturedStderr.Trim()}",
                    ex);
            }

            throw;
        }
        }
        finally
        {
            // Covers success, failure, and early throws: the secret file must
            // never outlive the launch attempt.
            TryDeleteVncPasswordFile(launchSpec);
            ReleaseStart(vm.Identity.Id);
        }
    }

    public async Task<ManagedVmSession?> TryReattachSessionAsync(
        VirtualMachine vm,
        VmProcessLockRecord lockRecord,
        string executablePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(lockRecord);

        if (_sessions.TryGetValue(vm.Identity.Id, out var existing) && existing.StateMachine.IsActiveProcessState)
        {
            return existing;
        }

        if (VmLockManager.IsMatchingOwnerAlive(lockRecord))
        {
            return null;
        }

        Process? proc = null;
        QmpClient? qmpClient = null;
        LogRotator? logRotator = null;
        ManagedVmSession? session = null;
        VmExclusiveLockHandle? adoptedLockHandle = null;

        try
        {
            proc = Process.GetProcessById(lockRecord.ProcessId);
            if (proc.HasExited || !VmLockManager.IsMatchingQemuProcessAlive(lockRecord))
            {
                proc.Dispose();
                proc = null;
                VmLockManager.ReleaseLockFile(vm.DirectoryPath);
                return null;
            }

            if (!string.IsNullOrWhiteSpace(vm.DirectoryPath))
            {
                adoptedLockHandle = await VmLockManager.TryAcquireLockForAdoptionAsync(vm.DirectoryPath, cancellationToken).ConfigureAwait(false);
                if (adoptedLockHandle is null)
                {
                    proc.Dispose();
                    proc = null;
                    return null;
                }

                DateTimeOffset? ownerStartTimeUtc = DateTimeOffset.UtcNow;
                try { ownerStartTimeUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime(); } catch { }
                try
                {
                    await adoptedLockHandle.WriteRecordAsync(
                        new VmProcessLockRecord
                        {
                            VmId = lockRecord.VmId,
                            ProcessId = lockRecord.ProcessId,
                            ProcessStartTimeUtc = lockRecord.ProcessStartTimeUtc,
                            QmpPort = lockRecord.QmpPort,
                            QmpPipeName = lockRecord.QmpPipeName,
                            VncPort = lockRecord.VncPort,
                            SerialPort = lockRecord.SerialPort,
                            ActiveAccelerator = lockRecord.ActiveAccelerator,
                            AcquiredAtUtc = lockRecord.AcquiredAtUtc,
                            OwnerPid = Environment.ProcessId,
                            OwnerStartTimeUtc = ownerStartTimeUtc,
                            SwtpmPid = lockRecord.SwtpmPid,
                            SwtpmPort = lockRecord.SwtpmPort
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    adoptedLockHandle.DeleteFileOnDispose = false;
                    adoptedLockHandle.Dispose();
                    adoptedLockHandle = null;
                    proc.Dispose();
                    proc = null;
                    return null;
                }
            }

            qmpClient = new QmpClient();
            if (!string.IsNullOrWhiteSpace(lockRecord.QmpPipeName))
            {
                await qmpClient.ConnectNamedPipeAsync(
                    lockRecord.QmpPipeName,
                    TimeSpan.FromSeconds(3),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await qmpClient.ConnectTcpLoopbackAsync(
                    lockRecord.QmpPort,
                    TimeSpan.FromSeconds(3),
                    cancellationToken).ConfigureAwait(false);
            }

            var endpoints = new QemuRuntimeEndpoints(
                QmpPort: lockRecord.QmpPort,
                VncPort: lockRecord.VncPort,
                SerialPort: lockRecord.SerialPort,
                GuestAgentPort: null,
                TpmEmulatorPort: null)
            {
                QmpPipeName = lockRecord.QmpPipeName ?? string.Empty
            };

            var launchSpec = new QemuLaunchSpec(
                ExecutablePath: executablePath,
                ArgumentList: [],
                WorkingDirectory: vm.DirectoryPath ?? Environment.CurrentDirectory,
                ActiveAccelerator: lockRecord.ActiveAccelerator,
                Endpoints: endpoints,
                FormattedCommandLine: $"{executablePath} (reattached PID {lockRecord.ProcessId})");

            var logPath = !string.IsNullOrWhiteSpace(vm.DirectoryPath)
                ? Path.Combine(VmDirectoryLayout.GetLogsDirectory(vm.DirectoryPath), "qemu-runtime.log")
                : Path.Combine(Path.GetTempPath(), $"winqemu-{vm.Identity.Id}.log");
            logRotator = new LogRotator(logPath);

            session = new ManagedVmSession(vm, launchSpec, proc, qmpClient, logRotator, adoptedLockHandle);
            adoptedLockHandle = null;
            var recordedSwtpmPid = lockRecord.SwtpmPid;
            if (recordedSwtpmPid is int adoptedSwtpmPid &&
                lockRecord.SwtpmStartTimeUtc is { } adoptedSwtpmStartTime &&
                VmLockManager.IsProcessAliveWithStartTime(adoptedSwtpmPid, adoptedSwtpmStartTime) &&
                ManagedVmSession.IsSwtpmProcess(adoptedSwtpmPid))
            {
                // Never adopt a recycled PID belonging to an unrelated process.
                session.AdoptedSwtpmPid = adoptedSwtpmPid;
                session.AdoptedSwtpmStartTimeUtc = adoptedSwtpmStartTime;
            }

            session.AttachProcessStreamsAndEvents();

            var status = await qmpClient.QueryStatusAsync(cancellationToken).ConfigureAwait(false);
            session.StartupHandshakeCompleted = true;
            var mappedState = session.StateMachine.MapQmpRunState(status.Status);
            session.StateMachine.TransitionTo(
                mappedState == VmState.Starting ? VmState.Running : mappedState,
                $"Reattached to running QEMU process PID {lockRecord.ProcessId} ({status.Status})");

            // Reattached VMs keep whatever VNC password their original process
            // was started with; it is not recoverable here (the secret file was
            // deleted after that start), so VncPassword stays null and the
            // display surface reports the auth failure honestly.

            if (!TryTrackSession(session))
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
                return null;
            }

            return session;
        }
        catch
        {
            if (adoptedLockHandle is not null)
            {
                adoptedLockHandle.DeleteFileOnDispose = false;
                try { adoptedLockHandle.Dispose(); } catch { }
            }

            if (session is not null)
            {
                try { session.PreserveLockFileForKeepRunningOnExit(); } catch { }
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            else
            {
                if (qmpClient is not null)
                {
                    try { await qmpClient.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                logRotator?.Dispose();
                proc?.Dispose();
            }
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _managerDisposed, 1) == 1)
        {
            return;
        }

        List<ManagedVmSession> sessions;
        lock (_sessionsGate)
        {
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var pending = _pendingSessionDisposals.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
