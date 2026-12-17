# DriveInventory

A Windows console tool that finds, re-addresses, identifies and tests Bosch Rexroth **IndraDrive** units over
Ethernet. It was written to inventory and check a room full of IndraDrive training units, and is built on Rexroth's
Easy Automation Library (EAL4DotNet, S/IP).

In one run it:

1. Finds every IndraDrive on a chosen network adapter.
2. Moves the drives to unique IP addresses on the PC's subnet, only after you confirm.
3. Reads identification data: type codes, serial numbers and operating hours for the drive and motor, plus the
   brake setup.
4. Asks for each unit's asset ID and stores it on the drive itself as well as in the results.
5. Runs guided hands-on tests (power, digital inputs, analog input).
6. Runs motion tests in easy startup mode (jog, holding brake check, drive-controlled homing, E-Stop).
7. Appends one row per drive to a CSV file.

An unattended mode (`--auto`) runs every test that needs no operator on a whole batch of drives.

> **Designed for bench testing, not machines.** This tool was built for IndraDrive **training demo units** on a
> bench: powered from 120 VAC, each driving a motor with only a **small, free-spinning wheel** on the shaft. Other
> configurations will likely need changes to the settings in `config/tests.json` or to the code (see
> [Assumptions](#assumptions)). Using it on an axis installed in a machine carries a much greater risk: the motion
> tests enable the drive, turn the axis and write parameters to the drive.
>
> Use it only on equipment you are responsible for, with the axis free to turn and nobody near it. Provided as is,
> without warranty (see [LICENSE](LICENSE)).

## Assumptions

The tests were written for, and only tried on, the bench setup above. In particular:

- **Rotary axis, free to turn, no load.** Jog turns the axis about 1.5 turns each way, and homing turns it until it
  finds its reference. There are no travel limits, so a linear axis or one with end stops could crash.
- **Homing on the encoder's reference mark, no home switch.** The tool sets S-0-0147 so a home switch is not
  evaluated; a unit that needs its home switch must be homed differently.
- **No load on the motor.** The brake check writes the nominal load P-0-0547 = 0 (stored in the drive) and lets the
  drive test against the brake's rated torque.
- **E-Stop drops the main contactor only.** On the trainers the E-Stop cuts mains power and the drive's own E-Stop
  function (P-0-0008) is inactive. The E-Stop test passes when the enabled drive drops out of operation, which may
  not match how a machine's safety circuit is wired.
- **Digital inputs 1–7 map to bits 0–6 of P-0-0303.** Only part of this mapping has been confirmed on hardware;
  check yours with `watch --ip A` and adjust `config/tests.json`.
- **Power limit is a minimum.** The DC bus must be at least 100 V, which suits 120 VAC trainers (≈ 160 V DC bus)
  and higher supply voltages alike. The mains peak is recorded but not judged.
- **No Sercos master** is controlling the drives, and the PC has an Ethernet adapter used only for the drives.

## What it changes on the drive

> **This tool overwrites drive configuration.** Before using it on a drive whose settings matter, save a full
> parameter backup (for example with IndraWorks). Read-only commands: `nics`, `discover`, `identify`, `info`,
> `params`, `watch`, `selftest`. `test` only sets the language and runs C0200 / C0500 (below).

**Stored in the drive** (kept after power off). Only values that differ are written; the motion test changes are
recorded as `old -> new` in the CSV column `motion_params_set`.

| When | Parameter | Set to |
|---|---|---|
| `inventory`, `setip` (after `y` or `--yes`) | IP address, subnet mask, gateway | Unique address on the PC's subnet |
| `inventory` (interactive, if the ID changes) | S-0-1302.0.3 Application type | Asset ID |
| `inventory`, `test`, `motion` | S-0-0265 Language | English (1), so diagnosis texts are the same on every drive (`driveLanguage` in `tests.json`, −1 = leave it) |
| Motion tests | P-0-1206 elements 1 / 2 | +/− jog velocity (30 rpm) |
| | P-0-1214 | Bits 0, 5, 8, 9, 10 cleared (direct fixed-value selection, motor potentiometer off) |
| | P-0-1201, P-0-1203, P-0-1211, P-0-1213 | Ramps (1000 rad/s²) |
| | P-0-1461, P-0-1463 | Setting-up mode ramp / deceleration, used by easy startup (100 rad/s²) |
| | S-0-0147 | Homing parameter, whole word `0b0000.0000.1010.0100` with the drive's direction (bit 0) kept: motor encoder, reference mark only (no home switch, travel range limit switch or positive stop), position to the reference point |
| | S-0-0448 | Bit 7 set: drive-controlled homing allowed with an absolute encoder (otherwise C0604) |
| | S-0-0150, S-0-0052 | Reference offset and reference distance = 0 |
| | S-0-0041, S-0-0042 | Homing velocity / acceleration (10 rpm, 1000 rad/s²) |
| Motion tests, only with a brake | P-0-0525 | Bits 9–11 and 15 cleared (check both directions, load torque determined during the check) |
| | P-0-0547 | Nominal load = 0 |
| | P-0-0548.0.0 – .0.3 | Brake check window, velocity and times (10°, 10 rpm, 1000 ms, 1000 ms) |

**Commands run by the hands-on tests** (before the power step): **C0200** switches the drive to operating mode if it
is not in it, and **C0500** clears a drive error. Some units only let the power be switched on in operating mode
without an error. What was done is recorded in `power_prep`.

**Commands run by the motion tests:**

- **C1500** clears the axis's existing reference point and **C0600** homes it again with the offsets above. On a
  machine this **replaces its home position**.
- **C4700** easy startup mode for the duration of the tests (ended afterwards).
- **C0400 / C0200** parameter mode, when a setting can only be changed there.
- **C2100** holding brake check.
- **C0500** clears a drive fault met during the tests, so they can go on, and a drive error left at the end (asks
  first in an interactive run). On an **RL** fault (for example F2008 "motor type has changed") this also makes the
  drive take over the connected motor's parameters.

While the axis moves, the tool also writes Drive ON (P-0-0120) and the velocity selection (P-0-1200); these are set
back to off / 0 when the tests end. The velocity command S-0-0036 is not written: easy startup ignores it, and drives
whose master communication maps it into the cyclic data refuse the write.

## Requirements

| Item | Detail |
|---|---|
| Drives | IndraDrive Cs HCS01 (basic MPB / advanced MPC), firmware MPx-20 or later. Tested on HCS01.1E-W0006 (MPB) and HCS01.1E-W0009 (MPC) with MSM019A motors. Other IndraDrive types have not been tested. |
| Protocol | S/IP (Sercos Internet Protocol, UDP/TCP 35021) via Rexroth EAL4DotNet 3.0.2.0 |
| PC | Windows with the .NET 8 SDK, and an Ethernet adapter dedicated to the drives |
| Master | None: the drives must not be under Sercos master control (diagnosis A0008 "NRT mode" or A0051 is fine) |

## Getting started

### 1. Get the Rexroth EAL package

EAL is not included in this repository. Obtain `eal4DotNetStandard20_3.0.2.0.zip` from Bosch Rexroth and unzip it
into `eal\` at the repository root, so that this file exists:

```
eal\eal4DotNetStandard20\bin\EAL.dll
```

The build stops with a clear message if it is missing.

### 2. Build

```powershell
dotnet build -c Release
```

Run this from the repository root; it builds `DriveInventory.sln` (the Core library and the console app). The
executable is `src\DriveInventory.Cli\bin\Release\net8.0-windows\win-x64\DriveInventory.exe`.

### 3. Run

```powershell
DriveInventory.exe nics                                # find your drive adapter
DriveInventory.exe discover --nic "Ethernet 6"         # see which drives answer (read-only)
DriveInventory.exe inventory --nic "Ethernet 6"        # full interactive run
DriveInventory.exe inventory --auto --nic "Ethernet 6" # unattended run
```

`--nic` takes the number from `nics`, the adapter's IPv4 address, or part of its name. Without it you are asked to
choose, and the choice is remembered.

If `discover` finds no drives, check that the drives are on the adapter you chose and that Windows Firewall allows
DriveInventory to receive UDP traffic (S/IP uses port 35021).

If it finds only some of them and the drives are **daisy-chained**, one bad port, cable or unpowered drive hides
every drive behind it. If IndraWorks misses the same drives, check the link LEDs after the last drive that was found.
`inventory --expect N` warns when fewer than N drives answer.

## Commands

| Command | What it does | Writes to drive? |
|---|---|---|
| `inventory [--nic N] [--operator NAME] [--gateway G] [--out file.csv\|folder] [--yes] [--no-ip] [--no-tests] [--no-motion] [--auto] [--expect N]` | Full run (below). `--expect N`: warn if fewer than N drives answer (interactive: browse again) | IPs (after confirm), asset ID, motion test settings |
| `motion --ip A [--auto]` | Motion tests on one drive, results printed | Yes |
| `test --ip A` | Hands-on tests on one drive, results printed | Language only (plus C0200 / C0500 before the power step) |
| `watch --ip A` | Live view: input bits, analog, DC bus, mains, E-Stop input, drive state, diagnosis | No |
| `nics` | List adapters, flagging ones with a gateway (probably the internet port) | No |
| `discover [--nic N]` | S/IP browse on one adapter | No |
| `identify [--nic N] [--mac M]` | Flash a drive's display | No |
| `setip [--nic N] [--yes]` / `setip --mac M --ip A [--mask] [--gateway]` | Plan and apply IPs / set one drive | Yes (after confirm) |
| `info --ip A` | Read the identity fields | No |
| `params --ip A [--grep REGEX] [--values]` | List all drive parameters (S-0-0017) by name | No |
| `selftest` | Offline checks of the IP planner, the `--out` path and the CSV file handling | No |

## Inventory run

**Interactive** (`inventory`):

1. The operator name is asked for and recorded.
2. Drives are found by S/IP browse on the chosen adapter, including drives on other subnets.
3. An IP plan is shown (current and proposed address for each drive). Nothing is written without `y`.
4. For each drive: communication check and identity read; the drive flashes its display while you confirm or enter
   its asset ID; then the hands-on tests and, after one more prompt, the motion tests.
5. One CSV row per drive is appended and a summary is printed.

**Unattended** (`inventory --auto --nic N`): one safety confirmation for the whole batch, then no further questions.
Before starting, check that every drive has mains or DC bus on, its E-Stop released, its axis free, a unique IP and
its cable connected. IPs are only changed if you add `--yes`. Per drive, identity and power are read, the motion
tests M0–M3 run, and the operator-only tests are recorded as `SKIPPED (unattended)`. A drive fault during the tests
is recorded and cleared without asking, and the tests go on (see Motion tests). A drive error left at the end is
cleared and noted.

### Asset ID

The asset ID is stored on the drive in **S-0-1302.0.3** (Application type: free text, up to 40 bytes, no effect on
drive function). If the drive already holds one, it is offered; otherwise the most recent ID recorded for that drive
serial in earlier results is offered; otherwise you type one. New or changed IDs are written to the drive and read
back. In `--auto` mode the existing ID is used and nothing is written.

## IP addressing

- A drive already on the adapter's subnet with a unique address keeps it; only mask and gateway are corrected.
- Any other drive keeps its last octet on the PC's network, if that address is free; otherwise it takes the next
  free address from a pool (`.1` is avoided, the pool starts at `.101`).
- "Free" is checked live: not the PC, network, broadcast, gateway or another drive's address, and no ARP or ping
  reply.
- Mask = the adapter's mask; gateway = the adapter's gateway, or else the last host address (`.254` on a /24).
- Settings are stored in the drive (persistent). The rules are in `config/ip_rules.json`.

A drive in **F2190** (duplicate IP) ignores all S/IP traffic, so it cannot be fixed over Ethernet: recover it by
rebooting, from the control panel, or over Sercos. The tool avoids creating conflicts in the first place.

## Tests

All test settings are in `src/DriveInventory.Core/config/tests.json` (copied to `config\` next to the executable). Results are `PASS`, `FAIL (reason)` or
`SKIPPED (reason)`.

### Hands-on tests (no parameters stored)

| Step | Operator action | Recorded | PASS |
|---|---|---|---|
| Power | The tool first puts the drive in operating mode and clears a drive error (see above). Then switch on the mains contactor (converter, `HCS…`) or DC bus (inverter) | DC bus S-0-0380, mains peak S-0-1702.0.1 (recorded only: inverters, and converters wired as inverters, have none) | DC bus ≥ 100 V |
| Digital inputs | Switch inputs 1–7 on, in any order | P-0-0303 bits 0–6 | All seen on |
| Analog input | + max, then − max, then off | P-0-0210 | ≥ +9 V, ≤ −9 V, \|off\| ≤ 0.5 V |

Each step shows live values; Enter records, S skips. `watch --ip A` shows the raw values, which helps to confirm the
input-to-bit mapping in `tests.json`.

### Motion tests (write to the drive, the axis moves)

**Setup:** the tool writes the parameters the tests depend on instead of trusting what is in the drive: jog
velocities (P-0-1206), fixed-value selection (P-0-1214), ramps, homing settings (S-0-0147, S-0-0150, S-0-0052,
S-0-0041, S-0-0042) and, for drives with a brake, the brake check settings (P-0-0525, P-0-0547, P-0-0548). Only
values that differ are written, and each change is recorded as `IDN old -> new`.

| Step | How it works | PASS |
|---|---|---|
| M0 Easy startup | Switches the drive to operating mode (C0200) and clears a drive error if needed, starts C4700, waits for power on, then Drive ON (P-0-0120 bit 15) so the drive holds at standstill (AF) | Easy startup active, drive in AF |
| M1 Jog | ±30 rpm for 3 s each way via P-0-1206 elements 1/2 (easy startup ignores S-0-0036) | Travel each way within ±10 % of expected (540°) |
| M2 Brake check | C2100, only if a holding brake is configured (P-0-0525 bit 2). Also records how long the check ran (`brake_check_s`) and how far the shaft moved from its start position (`brake_max_move_deg`); a check that stops early with C2103 is shorter | P-0-0539 bit 1 |
| M3 Homing | Clears any existing reference (C1500), then drive-controlled homing (C0600); the axis is left at 0 | Homed and within 1° of 0 |
| M4 E-Stop | Operator presses the E-Stop while the drive is enabled (skipped with `--auto`) | The drive leaves AF |

**Drive faults** during the tests (for example F2074 or F2008 when the drive changes to operating mode) are recorded
in the CSV column `motion_faults`, cleared with C0500 (an interactive run asks first) and the tests go on. A jog,
brake check or homing step that the fault interrupted is run once more, and its result shows the first attempt too
(`retryAfterFault` in `tests.json`). If the same fault comes back, more than `maxFaultClears` (2) faults were
cleared on the drive, or you decline, the remaining motion tests are skipped. Faults the drive logged in its error
memory during the tests (P-0-0192, entries newer than before the tests by P-0-0193) but the tool did not see itself
are added as `logged by drive`; the error the E-Stop test causes is not listed.

The drive state (bb / Ab / AF, error) is read from **P-0-0115**, not S-0-0135: both carry the same bits, but on
drives with Sercos master communication (KSM) S-0-0135 stays 0 when no master is connected.

**However a run ends** (finished, skipped with S, Ctrl+C or error), the tool sets the velocity selection to 0,
switches Drive ON off, clears any active command and ends easy startup mode. A drive error left at the end (for
example F2026 after the E-Stop) is cleared with C0500, after asking in an interactive run.

## Results

By default rows are appended to `Documents\DriveInventory\results\inventory_results.csv`. Use `--out` to choose
another file (`--out D:\runs\week1.csv`) or folder (`--out D:\runs`, which uses `inventory_results.csv` inside it);
environment variables such as `%USERPROFILE%` are expanded. Earlier asset IDs are looked up in every CSV in that
same folder, so keep a batch's results together. If the column layout changes, the old file is renamed to
`inventory_results_<yyyyMMdd_HHmmss>.csv` and a new `inventory_results.csv` is started, so the current results are
always in the same file (if the old file is open, for example in Excel, the new rows go to a time-stamped file
instead). The columns cover the run
(time, mode, operator, PC, adapter), asset ID, network settings before and after, identity fields, brake setup and
every test value and result. Identity fields are configured in `config/identity_fields.json` as CSV column → IDN.

## Project layout

The drive logic is in a class library, `DriveInventory.Core`, so other programs can use it; the console tool,
`DriveInventory.Cli`, is built on top of it. Shared build settings (framework, x64, version, EAL path) are in
`Directory.Build.props`.

| Path | Content |
|---|---|
| `src/DriveInventory.Core/Net/` | Adapter list and matching; S/IP Identify (flash) |
| `src/DriveInventory.Core/Drive/` | Browse, IP planning, SetIP with verification, read-only parameter access, asset ID on the drive |
| `src/DriveInventory.Core/Inventory/` | The inventory run (`InventoryRun`) and its options |
| `src/DriveInventory.Core/Tests/` | Hands-on and motion tests, test settings; `DriveControl.cs` is the only place that writes parameters or starts commands |
| `src/DriveInventory.Core/Report/` | CSV log, default results path, asset ID lookup in earlier results |
| `src/DriveInventory.Core/IOperator.cs` | Operator interaction used by Core: messages, questions, live values, stop request |
| `src/DriveInventory.Core/config/` | Identity fields, IP rules and test settings |
| `src/DriveInventory.Cli/Program.cs` | Commands, command-line options, self-test |
| `src/DriveInventory.Cli/ConsoleOperator.cs` | `IOperator` on the console: prompts, live status line, Ctrl+C |
| `src/DriveInventory.Cli/NicPrompt.cs` | Adapter table and adapter prompt |

## Related projects

- [rduffy190/ctrlx-drive-eng-skill](https://github.com/rduffy190/ctrlx-drive-eng-skill) (MIT): EAL-based CLI for
  ctrlX DRIVE
- [philippseith/gosip](https://github.com/philippseith/gosip) (MIT): S/IP in Go

## License

[MIT](LICENSE). This is an independent project, not affiliated with or endorsed by Bosch Rexroth AG. IndraDrive,
ctrlX and Sercos are trademarks of their respective owners. The Rexroth EAL package has its own license and is not
redistributed here.
