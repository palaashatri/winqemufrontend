# WinQEMU Security Model & Threat Boundaries (§56–§60, §81)

## 1. Local-Only Control & Display Transport (§10, §56)

- **QMP**: Control uses a local named pipe (pipe chardev, since the audit fix); loopback TCP is retained only in tests/fallback. `QemuCommandBuilder` emits QMP only on the local pipe/loopback and **normalizes** wildcard or LAN bind addresses (e.g. `0.0.0.0`, `192.168.1.5`) to `127.0.0.1` for generated endpoints rather than rejecting them.
- **VNC Embedded Display**: Bound strictly to `127.0.0.1:<display>`.
- **Serial Console & Guest Agent**: Bound strictly to `127.0.0.1`.
- **Port Forwarding**: User-mode NAT (`-netdev user`) defaults all `hostfwd` bindings to `127.0.0.1`; non-loopback `HostBindAddress` values are normalized to `127.0.0.1` by `QemuCommandBuilder`.

## 2. Principle of Least Privilege (§57)

- `WinQemu.App.exe` runs **unelevated** (`asInvoker` in `src/App/app.manifest`).
- Enabling Windows Hypervisor Platform (`HypervisorPlatform`) is isolated to an explicit user-triggered `dism.exe /Online /Enable-Feature /FeatureName:HypervisorPlatform /All /NoRestart` UAC elevation request (`WhpxDetector.CreateElevatedEnableWhpxProcessStartInfo()`).

## 3. Portable Package (`.qvm`) & Input Sanitization (§58, §59)

- **Zip-Slip Prevention**: `VmConfigurationStore.ImportPortablePackageAsync` validates canonical paths (`Path.GetFullPath`) for every archive entry before extraction, throwing `System.Security.SecurityException` on any `..` traversal attempt.
- **SecurityValidator scope**: `SecurityValidator` provides path-traversal guard and SHA-256 hashing helpers only — it contains no IP/endpoint logic. Endpoint normalization lives in `QemuCommandBuilder` (see §1 above).
- **Argument List Construction**: `QemuCommandBuilder` populates `ProcessStartInfo.ArgumentList` directly (never `cmd.exe /c` shell concatenation) and escapes QEMU commas (`EscapeQemuCommaValue`).
- **Credential Hygiene**: Transient unattended install passwords (`Autounattend.xml` / `cloud-init`) are never persisted in `vm.json` and are automatically redacted from logs and diagnostics reports by `LogRotator.RedactSecrets`.

## 4. Threat Model & Residual Risks (issue #10)

WinQEMU is a local, single-user desktop application. The following principals and residual exposures are accepted/documented rather than eliminated:

- **Other local users/processes**: Loopback TCP services are reachable by any local principal that can connect to `127.0.0.1` (across Windows users and logon sessions), including sandboxed processes. The serial console, guest agent, and swtpm control channel remain unauthenticated loopback TCP: another local process can inject/read console input, use the guest agent, or talk to the TPM emulator while a VM runs. Embedded VNC requires a per-boot password (see the VNC bullet below), so a local process cannot view or inject VNC input without it. QMP uses a local named pipe instead of loopback TCP (see §1), removing it from the loopback-TCP surface. Ephemeral ports are allocated by bind-close-rebind probing, so a local process can squat a soon-to-be-rebound port between allocation and QEMU bind (TOCTOU residual). Endpoint ports are recorded in `vm.lock.json` inside the VM directory.
- **Guest → host via user-mode NAT (10.0.2.2)**: A malicious or compromised guest can reach the host at `10.0.2.2`. Any host service listening on loopback/all interfaces that the guest can route to is therefore part of the guest's attack surface (residual).
- **VNC password**: QEMU 11 removed the QMP `set-password` command, so WinQEMU passes a per-boot password at launch via `-object secret,file=<vm>\security\vnc-password.txt` + `-vnc ...,password-secret=`. QEMU therefore never offers a passwordless VNC window for VMs started by WinQEMU. Residuals: a per-launch password file exists on disk from just before QEMU starts until the launch attempt ends (deleted on success and failure; deletion errors are suppressed, so it can remain after an abnormal exit; per-user profile ACLs are the only protection), the password is unrecoverable after a restart so reattached VMs cannot authenticate to their own VNC display, and VNC auth protects against other local principals, not against the guest itself.
- **GDB stub**: The GDB stub is opt-in per VM and off by default. When enabled it exposes an unauthenticated local debug stub on `127.0.0.1` (residual, only for opted-in VMs).

Within the same Windows user session, a malicious process running with the user's privileges can already read WinQEMU's files and configuration; the mitigations above target cross-user, cross-session, and guest-originated exposure.

## 5. Release Artifacts

CI publishes unpackaged self-contained ZIPs (the publish folder: executable plus runtime files; no MSIX is produced yet) and generates SHA-256 checksums in a separate job from the downloaded artifact. Artifacts are **not code-signed** (no signing certificate is configured in CI): checksums prove integrity against the workflow run that produced them, not publisher identity.
