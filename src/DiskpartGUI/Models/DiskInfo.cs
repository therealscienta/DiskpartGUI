namespace DiskpartGUI.Models;

/// <param name="IsSystemDisk">
/// True when the disk holds the running Windows installation or its system (EFI) partition
/// (<c>MSFT_Disk.IsBoot</c> / <c>IsSystem</c>). Such a disk must never be wiped.
/// </param>
/// <param name="IsUninitialized">
/// True when the disk has no partition table (<c>MSFT_Disk.PartitionStyle</c> is 0), as after
/// <c>diskpart clean</c>. False if the style could not be read.
/// </param>
public sealed record DiskInfo(
    int DiskNumber,
    string Model,
    long SizeBytes,
    string MediaType,
    string Status,
    string InterfaceType,
    bool IsSystemDisk = false,
    bool IsUninitialized = false
);
