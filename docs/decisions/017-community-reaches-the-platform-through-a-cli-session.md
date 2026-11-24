# ADR-017: Community reaches the Platform through a session of the packaged CLI

**Status:** Accepted
**Date:** 2026-11-24

Decided by the owner on 2026-11-24, before the VM test of the beta. This text
was written the same day on his instruction, from the code at `fa8b85f`.

## Context

[ADR-013](013-product-family-and-platform.md) makes Community, CLI, One and
Fleet peers over one Platform. The whitepaper of 6 October goes further (A2):
every first-party endpoint client uses the CLI process. The
[Architecture Drift Register](../00%20-%20Home/Architecture%20Drift%20Register.md)
recorded the gap as DR-01 and DR-02: Community composed the whole backend in its
own process with `IglooHost.AddCommunityBackend()`, and the command contract
allowed that as a private path. One and, since
[ADR-016](016-fleet-source-available-and-contract-apache.md), the Fleet Agent
already used the CLI process only.

Up to r36 one step of the wizard, Download, ran through the CLI, with one
process per request. The
[Architecture Convergence Plan](../02%20-%20Architecture/Architecture%20Convergence%20Plan.md)
put the rest (AC-09) behind AC-04 to AC-08: public
`migration.prepare/execute/verify` with an approval, secret custody, a recovery
proof and continuation across a reboot. None of those exists.

The owner had taken it that all of Community already went through the CLI. Told
that it did not, and that the plan put it later, he decided it is done now and
without waiting for AC-04 to AC-08.

One fact in the code shapes how. The preparation leaves in memory what the boot
registration needs when the user selects `Restart`
(`DirectInstallService`, `DirectInstallPreparationCompletion`). One process per
request loses it between the two calls. Writing it to disk for a later process
would let a registration act on the preparation of another day.

## Decision

1. **The executable boundary.** A first-party frontend composes no backend.
   Community reaches the Platform only through `Igloo.Cli.exe` packaged beside
   it. `IglooHost` composes the backend in the CLI process and in tests,
   nowhere else. A frontend may reference `Igloo.Core.Host` for the interface
   and model types its view models use.
2. **A session.** `Igloo.Cli.exe invoke --machine --session [profile]` keeps
   one process for many requests, as long as its caller lives. Requests run at
   the same time and each ends with its own result. A cancelled request still
   ends with a result. The process ends when its input closes; with work in
   flight it ends at once, as that work did when it ran inside the caller. It
   is a child of its caller, not a daemon: nothing survives the caller and
   nothing is written to disk for a later process. The frames of the machine
   transport keep their shape.
3. **A private capability family.** The `community` profile composes the
   Community backend and registers one capability per former Host call under
   `community.`, the mutations of the wizard included. The family is private:
   no other invocation of the CLI registers or lists it, it has no human
   command and no schema in the public contract, and it changes together with
   the wizard, which starts only the CLI of its own package.
4. **The same behaviour on both sides.** A result, a progress report and a
   failure arrive in the wizard as they did in one process. A failure travels
   as data and is raised again as the type the backend raised. The view models
   and the wizard's texts do not change because of the boundary.
5. **The client.** `Igloo.Cli.Client` is how a first-party frontend starts and
   talks to the CLI: `CliCommandClient` for one request per process,
   `CliCommandSession` for a session.

## What this does not decide

- **AC-04 to AC-08 stay open.** There is still no public
  `migration.prepare/execute/verify`, no approval artifact, no `SecretHandle`,
  no recovery proof and no continuation across a reboot. The private family is
  the wizard's own calls moved to another process. It is not a draft of those
  public capabilities and does not become one by being renamed.
- **Secrets.** The Linux account password crosses the pipe between the two
  processes. It is in no argument, journal or log line, and nothing protects it
  beyond that (AC-05).
- **Who may call.** A local process with administrator rights can start the
  same session and send the same requests, as it could start the wizard. The
  session does not authenticate its caller.
- **Governance of the public protocol.** How a public capability or the
  protocol changes stays with the
  [command contract](../spec/command-contract/README.md); the session is
  described there as part of the current transport.
- [ADR-014](014-boot-registration-is-not-gated.md) and
  [ADR-008](008-installers-never-partition.md) stand. The recovery planner is
  not a precondition of boot registration, and partitioning stays in the
  Platform.

## Consequences

- `Igloo.Cli.exe` now contains the code paths that change a disk, reachable
  through the `community` profile. "19 public capabilities, none destructive"
  describes the public surface only.
- The wizard and its backend are two processes. The backend writes
  `igloo-cli-<date>.log` beside the wizard's `igloo-<date>.log`, Task Manager
  shows `Igloo.Cli.exe` under iGloo, and the window appears after the session
  has started.
- If the CLI process ends between the preparation and `Restart`, the new
  process has no preparation and the wizard has to be started again.
- A new call from the wizard to the Platform gets a capability and a proxy,
  never a service registered in the wizard.
  `CommunityBackendTests.The_wizard_registers_no_backend_of_its_own` fails on
  the second.
- Every VM run before r37 ran the backend inside the wizard. The runs that
  prove the beta sentence start again at r37.
- DR-01 is decided for Community and DR-02 for first-party frontends:
  in-process dispatch is the CLI's own composition and a test seam, not a
  client interface. AC-01 is this record. The calls of AC-03 and AC-09 are
  moved for Community at L1; the VM evidence their acceptance asks for is open.

## Evidence

The change, its tests, the two probes on the host and what no VM has shown are
in the r37 section of
[Beta Baseline 2026-11-11](../13%20-%20Testing%20and%20Validation/Beta%20Baseline%202026-11-11.md).
