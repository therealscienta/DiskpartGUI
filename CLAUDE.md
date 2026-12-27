# CLAUDE.md — DiskpartGUI

Context for AI assistants working in this repository.

## Project Overview

C# WPF desktop application — a GUI frontend for the Windows `diskpart` command-line tool plus raw Win32 disk I/O. Users can view disk and partition information, perform add, delete, resize, and move partition operations, and wipe a whole disk (`diskpart clean`).

**Target:** Windows 10 1809+ x64, .NET 10, WPF

---

## Build Commands

```powershell
# Restore + build
dotnet restore DiskpartGUI.sln
dotnet build DiskpartGUI.sln --configuration Release

# Run all tests
dotnet test tests/DiskpartGUI.Tests/DiskpartGUI.Tests.csproj --configuration Release

# Publish portable single exe
dotnet publish src/DiskpartGUI/DiskpartGUI.csproj --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true --output ./publish/portable
```

---

## Key Architecture Decisions

### Why WMI for reads, diskpart for writes?
- WMI provides structured, parseable data via `Win32_DiskDrive`, `Win32_DiskPartition`, `Win32_LogicalDisk`
- diskpart is the proven, documented tool for partition modification
- Combining both avoids the fragility of parsing all diskpart output while keeping write operations reliable

### Why manual MVVM (no CommunityToolkit)?
- Keeps the project dependency-free beyond `System.Management`
- `ViewModelBase`, `RelayCommand`, `AsyncRelayCommand` are in `ViewModels/Infrastructure/`
- Simple and transparent — no source generators or magic attributes

### Why no DI container?
- The application has a shallow dependency graph
- Manual composition in `App.xaml.cs` `OnStartup` is clear and sufficient
- Avoids pulling in a DI framework for ~5 services

### Why diskpart script files instead of stdin pipe?
- Script file mode (`diskpart /s <file>`) is the officially documented approach
- stdin pipe mode is unreliable for output capture
- Scripts are written to `Path.GetTempPath()` as UTF-8 without BOM and deleted after execution

---

## Critical Gotchas

### diskpart exit code is always 0
diskpart returns exit code 0 even when operations fail. **Never** rely on exit code to detect errors.
Always parse stdout for error phrases. See `DiskpartService.ContainsError()` for the list.

### WMI must not run on the UI thread
WPF uses STA; WMI queries can deadlock. Always wrap WMI calls in `Task.Run(...)`.
See `WmiDiskService` — all public methods delegate to `Task.Run`.

### Elevation comes from app.manifest, not Process.Verb
`app.manifest` sets `requestedExecutionLevel level="requireAdministrator"`.
Do **NOT** set `ProcessStartInfo.Verb = "runas"` when launching diskpart — this causes a second UAC prompt.

### WMI partition Index is not the diskpart partition number
`Win32_DiskPartition.Index` is 0-based and skips partitions WMI hides (e.g. GPT MSR), so on a GPT disk the EFI partition can be WMI index 0 but partition 2 to diskpart. `select partition <wrong N>` either fails silently or selects a **different partition**.
`WmiDiskService` resolves the real number from `MSFT_Partition.PartitionNumber` (`root\Microsoft\Windows\Storage`), matched by starting offset, into `PartitionInfo.PartitionNumber`. Always pass `PartitionNumber` to diskpart; use `PartitionIndex` only for WMI `DeviceID` lookups. If `PartitionNumber` is null, refuse the operation.
Partitions WMI hides (MSR) are added from `MSFT_Partition` with `PartitionIndex = PartitionInfo.NoWmiIndex`; without them their space looked unallocated and was offered as a Move destination. MBR extended containers are skipped (they overlap their logical partitions).

### Win32_DiskDrive.Size is rounded down
It is cylinders × heads × sectors, up to ~8 MB short of the real size; partitions can end past it. `DiskInfo.SizeBytes` uses `MSFT_Disk.Size` when available.

### Reserved areas and alignment live in `DiskAlignment`
The first MiB (MBR / GPT header) and the last 132 KiB (backup GPT) are never free space, and new partition / move destinations are MiB-aligned. `DiskItemViewModel.BuildDisplayItems`, Add Partition (`LargestFreeRegion`), Extend and `GetFreeSpaceRegions` all use it — don't compute free space by hand.

### Add Partition on an uninitialized disk
After `clean`, or on a new disk, there is no partition table (`DiskInfo.IsUninitialized`, from `MSFT_Disk.PartitionStyle` = 0). Add Partition then runs `convert gpt` before `create partition`. That also creates a 16 MB Microsoft Reserved partition, so the size offered is reduced by it. On any empty disk no `offset=` is passed; diskpart picks the start. Never run `convert gpt` when the style is unknown or the disk has partitions.

### WPF projects don't get `System.IO` as an implicit using
WPF removes it (it clashes with `System.Windows.Shapes.Path`). Add `using System.IO;` where you need `IOException`, `File`, etc.

### Wrap every slow operation in `BeginBusy()`
`MainViewModel.BeginBusy()` returns a nestable scope that sets `IsBusy`, disables every command and shows the progress overlay in `MainWindow.xaml` (which also blocks clicks, so the selection can't change mid-operation). Wrap diskpart/WMI awaits in it, but **not** modal dialogs, and close the scope before calling `ShowError`. Capture `SelectedDisk`/`SelectedPartition` into locals before the first await.

### Wipe Disk must never target the Windows disk
`DiskInfo.IsSystemDisk` comes from `MSFT_Disk.IsBoot`/`IsSystem`; `DiskItemViewModel.IsSystemDisk` also treats any disk holding `%SystemDrive%` as a system disk in case the Storage query fails. `MainViewModel.WipeDiskAsync` refuses such disks before showing the dialog. Note `Win32_DiskPartition.BootPartition` is **not** usable for this: it is true for the EFI partition on any GPT USB stick.

### WMI size fields return UInt64, not long
`ManagementObject["Size"]` is `UInt64` boxed as `object`. Cast with `Convert.ToInt64(obj["Size"])`, not `(long)`.

### MSIX + admin elevation
The packaging project uses `rescap:Capability Name="runFullTrust"` which allows the app manifest's `requireAdministrator` to function inside MSIX. Without `runFullTrust`, the MSIX sandbox blocks elevation.

### "Move Partition" uses raw sector I/O, not diskpart
diskpart has no move command. The move feature opens `\\.\PhysicalDriveN` directly via Win32 `ReadFile`/`WriteFile`.
Copy direction matters: moving left → copy forward, moving right → copy backward (same as `memmove`).
Safety model, in order — keep all of it when changing the move code:
1. `RawDiskMoveService.ValidateMove` checks the move against the **live** layout (`IOCTL_DISK_GET_DRIVE_LAYOUT_EX`) before any write: source exists with the same size, destination MiB-aligned, inside the GPT usable range (MBR: ≥ 1 MiB and ≤ disk length), overlapping neither the source nor any other entry (incl. extended containers). The WMI-based free-space list is only a suggestion.
2. The volume is found by disk extents (`FindVolumeDevicePath`), so volumes without a drive letter are locked and dismounted too.
3. Copy, then `FlushFileBuffers`, then update the partition table. Because the destination never overlaps the source, a failed or cancelled copy leaves the source intact.
4. Failures throw `PartitionOperationException` whose message says what state the disk is in; the dialog shows it, and can't be closed mid-copy.
5. Boot/system/Windows partitions are refused in `MainViewModel` (boot records reference them by position).

### "Extend Partition" uses raw IOCTLs, not diskpart
diskpart's `extend` command goes through VDS (Virtual Disk Service), which caches stale partition layouts after a raw move — causing silent no-ops. The extend path uses:
1. `IOCTL_DISK_GROW_PARTITION` — grows the partition table entry directly through partmgr (synchronous, bypasses VDS)
2. `FSCTL_EXTEND_VOLUME` — extends the NTFS filesystem to fill the partition. The target sector count comes from the volume's length (`IOCTL_DISK_GET_LENGTH_INFO`) minus the backup boot sector, so retries are safe.
Only NTFS volumes with a drive letter are extended; both are checked **before** growing the partition.

### IOCTL_DISK_GROW_PARTITION triggers async PnP re-enumeration
After `IOCTL_DISK_GROW_PARTITION` returns, partmgr asynchronously notifies the PnP manager, which may briefly take the volume offline for re-enumeration. Opening a volume handle (for `FSCTL_EXTEND_VOLUME`) immediately after `GrowPartition` can fail or get a stale handle. `RawDiskMoveService.ExtendNtfsWithRetry` retries with back-off (up to ~3 s) to let the volume settle before extending the filesystem.

### diskpart output uses the system OEM code page, not UTF-8
On non-English Windows, diskpart writes error messages in the system OEM encoding (e.g. CP850 for Swedish). `App.xaml.cs` calls `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` at startup; `DiskpartService` sets `StandardOutputEncoding` / `StandardErrorEncoding` to `Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage)`.

### VDS errors from diskpart are split across two lines
diskpart emits `"Virtual Disk Service error:"` on one line and the detail message on the next line. `MainViewModel.ExtractDiskpartError` detects the trailing `:` pattern and joins the two lines before displaying the error.

### `shrink querymax` must be called before opening the Resize dialog
diskpart always exits 0; it silently shrinks less than requested if unmovable files block it.
`DiskpartService.QueryShrinkMaxAsync` runs `shrink querymax` first and parses the MB value.
`ResizePartitionViewModel.MaxShrinkMb` (0 = unknown/failed) gates `IsValid` and the slider minimum.

### ObservableCollection mutations need the UI thread
After async WMI results return, use `Application.Current.Dispatcher.Invoke(...)` to update collections.
See `MainViewModel.RefreshAsync()`.

---

## Versioning

The project uses **Semantic Versioning** (`MAJOR.MINOR.PATCH`). The version in `src/DiskpartGUI/DiskpartGUI.csproj` is patched automatically by the CI release workflow — you do **not** commit the bumped version. You only tag.

### Bump rules

| Change type | Bump |
|---|---|
| Crash fix, binding error, wrong output parsing, label/text correction | **Patch** (1.0.**X**) |
| UI tweak, performance improvement, no new user-visible feature | **Patch** |
| New partition operation (Add, Delete, Resize, Move) | **Minor** (1.**X**.0) |
| New dialog, new toolbar item, new user-visible capability | **Minor** |
| Enhancement to existing feature (e.g. shrink querymax, progress reporting) | **Minor** |
| Replacing WMI or diskpart with a different backend | **Major** (**X**.0.0) |
| Dropping Windows version support or .NET version upgrade that breaks compat | **Major** |
| Complete UI redesign affecting all screens | **Major** |

Pre-release suffix examples: `v1.2.0-beta.1`, `v1.2.0-rc.1` (GitHub marks these as pre-release automatically).

### Version evaluation checklist (before tagging)

1. Review commits since the last tag: `git log v1.0.0..HEAD --oneline`
2. Apply the bump rules above — if multiple change types, use the **highest** bump
3. Decide on the new version string (e.g. `1.1.0`)
4. Run `dotnet test` one last time to confirm all tests pass
5. Tag the commit and push the tag:
   ```bash
   git tag v1.1.0
   git push origin v1.1.0
   ```
   The `release.yml` workflow fires automatically, patches the csproj, builds, and creates the GitHub Release.

> **Always tag every release commit.** Every commit that represents a releasable change must have a `v*` tag pushed to origin. The tag is what triggers the release workflow — without it no GitHub Release is created and the csproj version is never patched. Never ship a release by pushing to `main` alone.

The `<Version>` in `DiskpartGUI.csproj` always stays at the last released value in the repo (or `1.0.0` initially). You do **not** manually edit it — CI does.

---

## Project Structure

```
src/DiskpartGUI/
├── app.manifest                    # requireAdministrator + DPI aware
├── App.xaml / App.xaml.cs         # Composition root (manual DI)
├── Models/                         # Immutable records: DiskInfo, PartitionInfo, LogicalDiskInfo,
│                                   #   FreeSpaceRegion, MoveProgress
├── Interop/
│   └── NativeDisk.cs               # All Win32 P/Invoke: CreateFile, ReadFile, WriteFile,
│                                   #   SetFilePointerEx, DeviceIoControl, IOCTL constants,
│                                   #   layout buffer helpers (BinaryPrimitives, no unsafe)
├── Services/
│   ├── IDiskService.cs             # WMI read interface
│   ├── IPartitionService.cs        # diskpart write interface (add/delete/resize/querymax/clean)
│   ├── IPartitionMoveService.cs    # Raw move interface
│   ├── IScriptBuilder.cs           # Fluent script builder interface
│   ├── IDialogService.cs           # Dialog abstraction (for testability)
│   ├── WmiDiskService.cs           # WMI implementation
│   ├── DiskpartService.cs          # diskpart execution + QueryShrinkMaxAsync
│   ├── DiskpartScriptBuilder.cs    # Script builder (fluent, chainable)
│   ├── RawDiskMoveService.cs       # Raw sector copy, partition table update, NTFS extend
│   └── WpfDialogService.cs         # Concrete WPF dialog service
├── ViewModels/
│   ├── Infrastructure/             # ViewModelBase, RelayCommand, AsyncRelayCommand
│   ├── IDiskBarItem.cs             # Interface shared by PartitionItemViewModel + FreeSpaceItemViewModel
│   ├── MainViewModel.cs            # Root VM
│   ├── DiskItemViewModel.cs        # Per-disk VM; BuildDisplayItems() merges partitions + free regions
│   ├── PartitionItemViewModel.cs   # Per-partition VM (includes RelativeWidth for DiskBar)
│   ├── FreeSpaceItemViewModel.cs   # Wraps FreeSpaceRegion for display in bar + DataGrid
│   ├── AddPartitionViewModel.cs    # Dialog VM
│   ├── DeletePartitionViewModel.cs # Dialog VM
│   ├── WipeDiskViewModel.cs        # Dialog VM (whole-disk clean confirmation)
│   ├── ResizePartitionViewModel.cs # Dialog VM (MaxShrinkMb, MinNewSizeMb from querymax)
│   └── MovePartitionViewModel.cs   # Dialog VM (two-phase: configure → in-progress)
├── Views/
│   ├── MainWindow.xaml             # Shell: toolbar, disk list, detail panel, status bar
│   ├── DiskDetailView.xaml         # Disk bar + partition DataGrid
│   ├── Dialogs/                    # Add/Delete/Resize/Move/Wipe/About dialogs (Window)
│   └── Controls/DiskBar.xaml      # Proportional partition visualization
├── Converters/                     # BytesToHuman, BoolToVisibility, PartitionTypeToColor
└── Resources/                      # Styles.xaml, Colors.xaml

tests/DiskpartGUI.Tests/
├── Services/                       # DiskpartScriptBuilderTests, DiskpartServiceTests,
│                                   #   RawDiskMoveServiceTests
├── ViewModels/                     # MainViewModelTests, dialog VM tests,
│                                   #   MovePartitionViewModelTests
└── Infrastructure/                 # RelayCommandTests, AsyncRelayCommandTests
```

---

## Testing Notes

- Unit tests use **xUnit** + **Moq**
- WMI tests are tagged `[Trait("Category", "Integration")]` and excluded from CI
- CI filter: `--filter "Category!=Integration"`
- `MainViewModel` tests mock `IDiskService`, `IPartitionService`, `IPartitionMoveService`, and `IDialogService`
- Do NOT mock `DiskpartScriptBuilder` in script builder tests — test the real implementation
- `AsyncRelayCommand` tests use `TaskCompletionSource` to control async timing

---

## What NOT to Do

- Do not run WMI queries on the UI thread
- Do not check diskpart exit code for success/failure — parse output instead
- Do not use `ProcessStartInfo.Verb = "runas"` — elevation is from app.manifest
- Do not write diskpart scripts with UTF-8 BOM (use `new UTF8Encoding(false)`)
- Do not attempt stdin pipe to diskpart — use script files only
- Do not store disk state outside the ViewModel refresh cycle — always re-read from WMI after mutations
- Do not update `ObservableCollection` from a background thread without Dispatcher.Invoke
