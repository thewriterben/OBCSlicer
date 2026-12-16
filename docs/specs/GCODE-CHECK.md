# G-code check — `obc-gcode-check/0.1` and `obc-gcode-dialect/0.1`

`obcslice gcode check` reads a G-code file and refuses it unless every line is one it can read the way the printer would, every command is declared, every nozzle and bed target is within a stated maximum, and every move stays inside the machine's envelope. It reads the G-code itself: the slicer's settings, the profile and the slice record are not consulted, so a file that was edited after slicing is judged by what it now says.

It sends nothing anywhere and starts no other program. It reads the files named on its command line and writes one record.

```
obcslice gcode check --gcode FILE --machines JSON --machine-id ID --material JSON
                     --dialect JSON [--dialect JSON]... --out FILE
```

| Flag | What it names |
|---|---|
| `--gcode` | The G-code file. |
| `--machines`, `--machine-id` | An OpenBuildCore machines file (`example/machines.json` there) and the `machine_id` of one machine in it. |
| `--material` | One OpenPartsCore material record (`data/material/<name>.json` there). |
| `--dialect` | One or more dialect files (below). `dialects/klipper-base.json` is the one this repository ships. |
| `--out` | Where the record goes. It may not be one of the input files. |

Exit codes: `0` accepted, `1` refused, `2` invalid arguments or inputs. A record is written for `0` and for `1`, never for `2`.

## What refuses a file

One finding is enough. Each finding has a line number, a kind, the command if one was read, and a sentence. The sentence is the program's own words with the command's name, a parameter's name and numbers in them; no other text from the file is copied into a finding.

| Kind | When |
|---|---|
| `unreadable_line` | The line is outside the syntax below. |
| `bad_number` | A value that must be a number is not a plain decimal. |
| `duplicate_parameter` | The same parameter twice on one line. |
| `persistent_write` | `M500` or `SAVE_CONFIG`. No dialect can declare these. |
| `unknown_command` | No loaded dialect declares the command. |
| `undeclared_parameter` | The command is declared, but not with this parameter. |
| `missing_parameter` | A command declared with a temperature parameter is given without it. |
| `nozzle_temperature_out_of_range`, `bed_temperature_out_of_range` | A target above the maximum, or below 0. |
| `nozzle_temperature_no_limit`, `bed_temperature_no_limit` | A target other than 0 when neither record states a maximum. |
| `positioning_mode_unknown` | A move names X, Y or Z before the file has said `G90` or `G91`, or after a command with the role `opaque`. |
| `position_unknown` | A relative move on an axis whose position the file has not set. |
| `move_outside_envelope` | A move takes an axis below 0 or above the machine's size on that axis. |

The record keeps the first 100 findings and counts the rest (`finding_count`, `findings_truncated`).

## Limits, and where they come from

- **Envelope.** `envelope_mm.x`, `.y`, `.z` of the machine. Each axis is taken to run from 0 to that size. `TODO(source)`: no machine record states where its envelope starts, and the K2 Plus's origin has not been read from the printer. A machine whose axis starts elsewhere needs a field for it in the machine record (OpenBuildCore) before this check is right for it.
- **Nozzle maximum.** `attributes.normalised.nozzle_temp_c.max` of the material record, which the record must have. If the machine states `constraints.max_nozzle_temp_c` and it is lower, that is the limit. The record says which one was used (`limits.nozzle_c.from`: `material` or `machine`).
- **Bed maximum.** The lower of `attributes.normalised.bed_temp_c.max` and `constraints.max_bed_temp_c`, of those that are stated. If neither is, there is no limit, and any bed target other than 0 is refused (`bed_temperature_no_limit`). On 2026-12-15 this is the case for `material/creality-ender-fast-pla` on `k2-plus`: that material record has no bed range and no machine record states a `max_bed_temp_c` (the version 1 records write it as null).

The machine record must carry `schema_version` 0 or 1. That is the machine's own version, not the file's: one file may hold machines of both (OpenBuildCore ADR-0011). The material record must carry `schema_version` 0. A record of another version is refused (exit 2), not read on a guess.

A version 1 machine record writes every limit out and puts null where none is known. A null `constraints.max_nozzle_temp_c` or `max_bed_temp_c` in a version 1 record is read as not stated, the same as a key left out, and never as 0. A null in a version 0 machine record, in `envelope_mm` or in a material record is refused. The check reads four fields of a machine (`envelope_mm` and the two maxima) and does not hold a version 1 record to the rest of its schema: a limit key left out of one is read as not stated, and refusing that record is the work of OpenBuildCore's own validator.

A number in a record must be a plain JSON number without an exponent. All arithmetic is decimal; no value passes through a binary float.

There is no lower temperature limit: a target of 0 turns a heater off and is always allowed, and a target between 0 and the maximum is allowed whatever the material's minimum is.

## Syntax

The reader accepts a narrow form of G-code and refuses the rest. The rule behind each refusal is the same: where this reader and the printer's reader could take different meanings from the same bytes, the line is refused, so the check never passes a file on a reading the printer does not share.

The printer's reader is taken to be Klipper's, as read on 2026-12-13 from `klippy/gcode.py` and `klippy/extras/virtual_sdcard.py` on the master branch of `Klipper3d/klipper`. `TODO(source)`: the K2 Plus runs Creality's build of Klipper, and its copy of these two files has not been read. Until it is, the statements below are about upstream Klipper.

- A line ends at LF. One CR before it is dropped. (`virtual_sdcard.py` splits what it reads at `\n`; `gcode.py` strips the line.)
- Any other control character except a tab refuses the line, in a comment too. Klipper does not end a line at a lone CR; a reader that did would see a command where Klipper sees the rest of a comment.
- Everything from the first `;` is a comment and is not read. (`gcode.py` cuts the line at the first `;`.)
- Before the comment, only printable ASCII and tabs; no `"`, `'`, `#`, backslash or `*`. Klipper reads the parameters of an extended command with `shlex`, where quotes and backslashes change how the line splits and `#` starts a comment; for a traditional command `#` starts no comment. `*` is where a checksum would go.
- A line is at most 1 MiB, and at most 4096 characters before the comment.
- Words are separated by spaces or tabs. The first word is the command. Case does not matter for names (Klipper upper-cases the line; its reference says extended commands are not case sensitive).
- A traditional command is a letter, digits, and optionally a `.` and more digits: `G1`, `M104`. Its parameters are each one letter followed by nothing or by a plain decimal number. `G1 X10Y20` is refused: Klipper reads it as X and Y, and a reader that splits at spaces does not.
- An extended command is letters and `_`, with digits only at the end: `START_PRINT`. Its parameters are each `NAME=VALUE` with one `=`. A name with digits inside it (`T0_LOAD`) is refused: Klipper takes the command name from the first run of letters and the digits after it.
- A line number (`N10 M500`) is not understood: `N10` is read as the command, and no dialect declares it. Klipper would skip the `N10` and run what follows.
- A parameter given twice is refused. Klipper keeps the later one.
- A number is an optional sign, digits, and at most one `.`, up to 32 characters. No exponent, no `0x`, no `nan` or `inf`, though Python's `float()` accepts some of these.

## Dialect files — `obc-gcode-dialect/0.1`

A dialect says which commands may appear, with which parameters, and what each means to the check. A command or a parameter that no loaded dialect declares is refused.

```jsonc
{
  "record": "obc-gcode-dialect/0.1",
  "id": "klipper-base",                 // a-z 0-9 - _ . /, at most 64
  "note": "...",                        // free text, not read
  "commands": {
    "G1":   { "role": "move", "params": { "X": "x", "Y": "y", "Z": "z", "E": "number", "F": "number" },
              "source": "..." },        // where the command and its parameters are documented
    "M104": { "params": { "S": "nozzle_temperature", "T": "number" }, "source": "..." },
    "START_PRINT": { "role": "opaque",
                     "params": { "EXTRUDER_TEMP": "nozzle_temperature", "BED_TEMP": "bed_temperature" } }
  }
}
```

A command may have `role`, `params`, `source` and `note`, and nothing else.

| Role | Effect on the check |
|---|---|
| `passive` (the default) | None beyond its parameters. |
| `move` | Its `x`, `y`, `z` parameters are positions or distances, by the current mode. Traditional commands only. |
| `absolute`, `relative` | Sets the positioning mode. |
| `home` | The axes it names, or all three if it names none, have an unknown position afterwards. Traditional commands only. |
| `opaque` | What the command does is on the printer. Afterwards the positioning mode and all three positions are unknown. Every macro should have this role. |

| Parameter kind | Meaning |
|---|---|
| `x`, `y`, `z` | A coordinate on that axis. Only on a `move`. |
| `number` | Must be a plain decimal number; not checked against anything. |
| `nozzle_temperature`, `bed_temperature` | A number held to the limit above. The command is refused without it. |
| `flag` | A letter with or without a number (`G28 X`). Traditional commands only. |
| `text` | Any value the syntax allows. Extended commands only. |

Several dialect files are read as one. Two files may not declare the same command or carry the same id, so the result does not depend on the order they are named in. No dialect may declare `M500` or `SAVE_CONFIG`.

`dialects/klipper-base.json` holds the commands Klipper's reference lists as its standard G-code, each with the place on `https://www.klipper3d.org/G-Codes.html` it was read from on 2026-12-13. It declares no macro and no extended command, so a file that uses a start or end macro is refused until a dialect for that printer is loaded with it. It leaves out, on purpose: `G92` with X, Y or Z, which would move the file's coordinates away from the machine's; `G2` and `G3`, since arcs are not followed; `M112`; `M117`, whose free text is outside the syntax above.

There is no dialect for the K2 Plus yet. `TODO(source)`: its macros (the names, their parameters, which of them set a temperature) have to be read from the printer's own macro file, not from a slicer profile.

## What an accepted file has not been checked for

The same list is written into every record as `not_checked`.

- What a macro, or any other command with the role `opaque`, does on the printer. Only the parameters the file passes to it are checked. A macro can heat, move, set an offset or change what a later command means, and none of that is in the file.
- Where the machine's envelope starts (above).
- Feed rates, accelerations and extrusion amounts.
- A lower temperature limit.
- The chamber. No command for it is declared, so a file that sets a chamber temperature is refused as an unknown command.
- Where the file came from. The record holds the file's SHA-256 and nothing about the slicer, the profile or the design.

## Record — `obc-gcode-check/0.1`

Canonical JSON, as for the slice record (`SLICE-RECORD.md`): keys sorted, no whitespace, numbers that are measurements written as strings. The record holds no time and no path, so the same inputs give the same bytes.

```jsonc
{
  "record": "obc-gcode-check/0.1",
  "verdict": "refused",                              // or "accepted"
  "gcode":    { "name": "part.gcode", "sha256": "<hex>", "bytes": 52, "lines": 2, "commands": 1, "moves": 0 },
  "machine":  { "machine_id": "k2-plus", "file_name": "machines.json", "file_sha256": "<hex>" },
  "material": { "id": "material/creality-hyper-pla", "file_name": "creality-hyper-pla.json", "file_sha256": "<hex>" },
  "dialects": [ { "id": "klipper-base", "file_name": "klipper-base.json", "file_sha256": "<hex>" } ],
  "limits": {
    "x_mm": { "min": "0", "max": "350" }, "y_mm": { "min": "0", "max": "350" }, "z_mm": { "min": "0", "max": "350" },
    "nozzle_c": { "max": "230", "from": "material" },
    "bed_c":    { "max": "60",  "from": "material" }  // max null and from "none" when no record states one
  },
  "findings": [ { "line": 2, "kind": "nozzle_temperature_out_of_range", "command": "M104",
                  "detail": "M104 S 999 is above 230, the material record's maximum" } ],
  "finding_count": 1,
  "findings_truncated": false,
  "not_checked": [ "..." ],
  "tool": { "name": "obcslice", "version": "0.1.0" }
}
```

`gcode.sha256` is the hash of the bytes that were checked, taken while they were read. Whoever hands the file on (by hand to the printer today) must compare that hash with the file in hand: the check says nothing about a file with another hash.

## The corpus

`tests/obcslice.Tests/gcode/bad/` holds files that must be refused. The first line of each is a comment naming the one kind of finding it must produce: `; expect: persistent_write`. The test reads every `*.gcode` there, so a new bad file is a new case with no change to the code. `gcode/good/` holds files that must be accepted. Cases that need bytes git would not keep as written (a lone CR, a NUL, a byte order mark) are built in `GcodeTests.cs`.
