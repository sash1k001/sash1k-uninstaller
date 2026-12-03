using Microsoft.Win32;

namespace Sash1k.Uninstaller.Core;

public enum AppKind { Desktop, Windows }

public sealed record RegistryAddress(RegistryHive Hive, RegistryView View, string SubKey);

public sealed record InstalledApp(
    string Id,
    AppKind Kind,
    string Name,
    string Publisher = "",
    long? SizeBytes = null,
    string? InstallLocation = null,
    string? UninstallCommand = null,
    bool IsMsi = false,
    RegistryAddress? UninstallKey = null,
    string? PackageFullName = null,
    string? PackageFamilyName = null,
    bool CanUninstall = true,
    string? BlockReason = null,
    string? IconLocation = null);

public sealed record AppListing(IReadOnlyList<InstalledApp> Apps, IReadOnlyList<string> Warnings);

public sealed record UninstallResult(
    bool Succeeded, bool Cancelled = false, bool RestartRequired = false, string? Message = null);

public enum LeftoverKind { File, Folder, Registry }

public sealed record LeftoverItem(LeftoverKind Kind, string Location, RegistryAddress? Registry = null);

public sealed record CleanupFailure(LeftoverItem Item, string Message);

public sealed record CleanupResult(int Removed, IReadOnlyList<CleanupFailure> Failures);
