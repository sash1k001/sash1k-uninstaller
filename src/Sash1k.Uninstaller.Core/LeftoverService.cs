using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Sash1k.Uninstaller.Core;

public sealed class LeftoverService
{
    private static readonly StringComparer WindowsNames = StringComparer.OrdinalIgnoreCase;
    private const StringComparison WindowsComparison = StringComparison.OrdinalIgnoreCase;
    private static readonly HashSet<string> SharedNames = new(WindowsNames)
    {
        "Application", "Applications", "AppData", "App", "Apps", "bin", "Cache", "Classes",
        "Clients", "Common", "Common Files", "Config", "Data", "Defaults", "Desktop", "Documents",
        "Downloads", "Drivers", "Files", "Installer", "Installers", "Logs", "Microsoft",
        "ModifiableWindowsApps", "Packages", "Policies", "Program Files", "Program Files (x86)",
        "ProgramData", "Programs", "Public", "RegisteredApplications", "Registered Applications",
        "Resources", "Services", "Settings", "Setup", "Shared", "Software", "StartMenuInternet",
        "Support", "System", "System32", "Temp", "Tools", "Uninstall", "Update", "Updater", "Users",
        "Windows", "WindowsApps", "WOW6432Node", "WOWAA32Node"
    };

    private static readonly string[] DataFileExtensions = [".cfg", ".conf", ".ini", ".json", ".log", ".xml"];
    private static readonly Regex PackageFamilyPattern = new(
        @"\A[A-Za-z0-9][A-Za-z0-9.-]{2,49}_[A-Za-z0-9]{13}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeviceNamePattern = new(
        @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IdentitySeparators = new(@"[^\p{L}\p{Nd}]+", RegexOptions.CultureInvariant);

    public IReadOnlyList<LeftoverItem> Scan(InstalledApp app, IReadOnlyCollection<InstalledApp> remainingApps)
    {
        var matches = new List<LeftoverItem>();
        foreach (var candidate in GetCandidates(app, remainingApps).DistinctBy(ItemKey, WindowsNames))
        {
            try
            {
                if (Exists(candidate))
                    matches.Add(candidate);
            }
            catch (Exception ex) when (IsScanError(ex))
            {
                // Inaccessible or ambiguous locations are outside the verified cleanup set.
            }
        }

        var directories = matches.Where(item => item.Kind == LeftoverKind.Folder).ToArray();
        return matches.Where(item => item.Kind == LeftoverKind.Registry ||
                !directories.Any(directory => IsDescendant(item.Location, directory.Location)))
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Location, WindowsNames)
            .ToArray();
    }

    public CleanupResult Remove(
        InstalledApp app,
        IReadOnlyCollection<LeftoverItem> items,
        IReadOnlyCollection<InstalledApp> remainingApps)
    {
        var approved = Scan(app, remainingApps).ToDictionary(ItemKey, WindowsNames);
        var failures = new List<CleanupFailure>();
        int removed = 0;
        foreach (var item in items.DistinctBy(ItemKey, WindowsNames))
        {
            if (!approved.TryGetValue(ItemKey(item), out var current))
            {
                failures.Add(new(item, "Элемент больше не найден среди подтверждённых остатков."));
                continue;
            }

            try
            {
                if (Delete(current))
                    removed++;
                else
                    failures.Add(new(current, "Элемент уже отсутствует."));
            }
            catch (Exception ex) when (IsScanError(ex))
            {
                failures.Add(new(current, ex.Message));
            }
        }
        return new(removed, failures);
    }

    private static IEnumerable<LeftoverItem> GetCandidates(
        InstalledApp app,
        IReadOnlyCollection<InstalledApp> remainingApps)
    {
        string? localData = SpecialFolder(Environment.SpecialFolder.LocalApplicationData);
        var remainingLocations = remainingApps.Select(other => LocalPath(other.InstallLocation))
            .OfType<string>()
            .ToArray();

        if (app.Kind == AppKind.Windows)
        {
            string? family = app.PackageFamilyName;
            if (localData is null || family is null || !PackageFamilyPattern.IsMatch(family) ||
                remainingApps.Any(other => WindowsNames.Equals(other.PackageFamilyName, family)))
                yield break;

            string packageData = Path.Combine(localData, "Packages", family);
            if (!OverlapsAnyLocation(packageData, remainingLocations))
                yield return new(LeftoverKind.Folder, packageData);
            yield break;
        }

        string? publisher = SafeProductName(app.Publisher) ? app.Publisher.Trim() : null;
        string? install = LocalPath(app.InstallLocation);
        var dataRoots = new[]
        {
            localData,
            SpecialFolder(Environment.SpecialFolder.ApplicationData),
            SpecialFolder(Environment.SpecialFolder.CommonApplicationData)
        }.OfType<string>().Distinct(WindowsNames).ToArray();

        var installRoots = new[]
        {
            SpecialFolder(Environment.SpecialFolder.ProgramFiles),
            SpecialFolder(Environment.SpecialFolder.ProgramFilesX86)
        }.OfType<string>().Concat(dataRoots);

        if (install is not null && !installRoots.Any(root => IsApprovedInstallPath(install, root, localData)))
            install = null;

        var names = GetProductNames(app, install, publisher);
        if (names.Count == 0)
            yield break;

        var installedIdentities = remainingApps.Where(other => other.Kind == AppKind.Desktop)
            .SelectMany(other => GetProductNames(other, LocalPath(other.InstallLocation), other.Publisher)
                .Concat([other.Name, other.Publisher]))
            .Select(Identity)
            .ToHashSet(WindowsNames);
        names.RemoveWhere(name => AmbiguousName(name, installedIdentities));

        if (install is not null && names.Contains(Path.GetFileName(install)) &&
            !OverlapsAnyLocation(install, remainingLocations))
            yield return new(LeftoverKind.Folder, install);

        foreach (string name in names)
        {
            foreach (string root in dataRoots)
            {
                foreach (var item in DataCandidates(Path.Combine(root, name), remainingLocations))
                    yield return item;

                if (publisher is not null)
                    foreach (var item in DataCandidates(Path.Combine(root, publisher, name), remainingLocations))
                        yield return item;
            }

            foreach (var (hive, view) in RegistryViews())
            {
                yield return RegistryCandidate(hive, view, $@"Software\{name}");
                if (publisher is not null)
                    yield return RegistryCandidate(hive, view, $@"Software\{publisher}\{name}");
            }
        }
    }

    private static IEnumerable<LeftoverItem> DataCandidates(string stem, string[] remainingLocations)
    {
        if (OverlapsAnyLocation(stem, remainingLocations))
            yield break;

        yield return new(LeftoverKind.Folder, stem);
        foreach (string extension in DataFileExtensions)
        {
            string file = stem + extension;
            if (!OverlapsAnyLocation(file, remainingLocations))
                yield return new(LeftoverKind.File, file);
        }
    }

    private static HashSet<string> GetProductNames(InstalledApp app, string? install, string? publisher)
    {
        var names = new HashSet<string>(WindowsNames);
        string displayName = app.Name.Trim();
        if (SafeProductName(displayName) && !WindowsNames.Equals(displayName, publisher))
            names.Add(displayName);

        // A shorter alias must come from the registered directory and match whole leading words.
        string? leaf = Path.GetFileName(install);
        if (leaf is not null && SafeProductName(leaf) && !WindowsNames.Equals(leaf, publisher) &&
            (WindowsNames.Equals(Identity(displayName), Identity(leaf)) ||
             Identity(displayName).StartsWith(Identity(leaf) + " ", WindowsComparison)))
            names.Add(leaf);

        return names;
    }

    private static string Identity(string name) => IdentitySeparators.Replace(name, " ").Trim();

    private static bool AmbiguousName(string name, IEnumerable<string> installedIdentities)
    {
        string identity = Identity(name);
        return installedIdentities.Any(installed => WindowsNames.Equals(identity, installed) ||
            installed.StartsWith(identity + " ", WindowsComparison));
    }

    private static bool SafeProductName(string name)
    {
        string segment = name.Trim();
        return segment.Length is >= 3 and <= 100 && char.IsLetterOrDigit(segment[0]) &&
            IsPathSegment(segment) && !SharedNames.Contains(segment);
    }

    private static bool IsPathSegment(string name) => name.Length > 0 &&
        !name.EndsWith('.') && !name.EndsWith(' ') &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !DeviceNamePattern.IsMatch(name.Split('.')[0]);

    private static string? LocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string path = value.Trim().Trim('"');
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/'))
            return null;

        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return path[3..].Split(Path.DirectorySeparatorChar).All(IsPathSegment) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? SpecialFolder(Environment.SpecialFolder folder) =>
        LocalPath(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));

    private static bool IsApprovedInstallPath(string path, string root, string? localData)
    {
        if (!IsDescendant(path, root))
            return false;

        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        return !parts.Any(SharedNames.Contains) ||
            (WindowsNames.Equals(root, localData) && WindowsNames.Equals(parts[0], "Programs") &&
             parts.Length > 1 && !parts.Skip(1).Any(SharedNames.Contains));
    }

    private static bool OverlapsAnyLocation(string path, IEnumerable<string> installedLocations) =>
        installedLocations.Any(other => WindowsNames.Equals(path, other) ||
            IsDescendant(path, other) || IsDescendant(other, path));

    private static bool IsDescendant(string path, string potentialParent) =>
        path.Length > potentialParent.Length &&
        path[potentialParent.Length] == Path.DirectorySeparatorChar &&
        path.StartsWith(potentialParent, WindowsComparison);

    private static IEnumerable<(RegistryHive Hive, RegistryView View)> RegistryViews()
    {
        if (Environment.Is64BitOperatingSystem)
        {
            // These HKCU\Software product paths are shared across WOW64 views.
            yield return (RegistryHive.CurrentUser, RegistryView.Registry64);
            yield return (RegistryHive.LocalMachine, RegistryView.Registry64);
            yield return (RegistryHive.LocalMachine, RegistryView.Registry32);
        }
        else
        {
            yield return (RegistryHive.CurrentUser, RegistryView.Default);
            yield return (RegistryHive.LocalMachine, RegistryView.Default);
        }
    }

    private static LeftoverItem RegistryCandidate(RegistryHive hive, RegistryView view, string path)
    {
        string prefix = hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM";
        string suffix = hive == RegistryHive.LocalMachine ? view switch
        {
            RegistryView.Registry32 => " (32 бит)",
            RegistryView.Registry64 => " (64 бит)",
            _ => ""
        } : "";
        return new(LeftoverKind.Registry, $@"{prefix}\{path}{suffix}", new(hive, view, path));
    }

    private static string ItemKey(LeftoverItem item) => item.Registry is { } address
        ? $"{item.Kind}:{address.Hive}:{address.View}:{address.SubKey}"
        : $"{item.Kind}:{item.Location}";

    private static bool Exists(LeftoverItem item)
    {
        if (item.Registry is { } address)
        {
            using var key = OpenRegistryPath(address, address.SubKey);
            return key is not null;
        }

        return GetPhysicalAttributes(item.Location) is FileAttributes attributes &&
            attributes.HasFlag(FileAttributes.Directory) == (item.Kind == LeftoverKind.Folder);
    }

    private static bool Delete(LeftoverItem item)
    {
        if (item.Registry is { } address)
        {
            int separator = address.SubKey.LastIndexOf('\\');
            using var parent = OpenRegistryPath(address, address.SubKey[..separator]);
            if (parent is null)
                return false;

            string name = address.SubKey[(separator + 1)..];
            using var key = OpenRegistryChild(parent, name, address.View);
            if (key is null)
                return false;

            ValidateRegistryTree(key, address.View);
            return DeleteRegistryChild(parent, name, address.View);
        }

        if (!Exists(item))
            return false;

        if (item.Kind == LeftoverKind.Folder)
            DeleteDirectoryTree(item.Location);
        else
            File.Delete(item.Location);
        return true;
    }

    private static void DeleteDirectoryTree(string root)
    {
        // Validate the entire tree first. Delete explicit entries bottom-up, never follow a link.
        var pending = new Stack<string>();
        var entries = new List<(string Path, FileAttributes Attributes)>();
        pending.Push(root);
        while (pending.TryPop(out string? path))
        {
            if (GetPhysicalAttributes(path) is not FileAttributes attributes)
                continue;

            entries.Add((path, attributes));
            if (attributes.HasFlag(FileAttributes.Directory))
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    pending.Push(child);
        }

        for (int index = entries.Count - 1; index >= 0; index--)
        {
            var (path, oldAttributes) = entries[index];
            if (GetPhysicalAttributes(path) is not FileAttributes attributes)
                continue;
            bool isDirectory = attributes.HasFlag(FileAttributes.Directory);
            if (isDirectory != oldAttributes.HasFlag(FileAttributes.Directory))
                throw new IOException("Элемент изменился во время очистки.");

            if (isDirectory)
                Directory.Delete(path, recursive: false);
            else
                File.Delete(path);
        }
    }

    private static FileAttributes? GetPhysicalAttributes(string path)
    {
        string current = Path.GetPathRoot(path)!;
        foreach (string part in path[current.Length..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Символьная ссылка или точка подключения пропущена.");

            if (WindowsNames.Equals(path, current))
                return attributes;
        }

        return null;
    }

    private static RegistryKey? OpenRegistryPath(RegistryAddress address, string path)
    {
        RegistryKey? key = RegistryKey.OpenBaseKey(address.Hive, address.View);
        try
        {
            foreach (string name in path.Split('\\'))
            {
                var next = OpenRegistryChild(key, name, address.View);
                key.Dispose();
                key = next;
                if (key is null)
                    return null;
            }

            RegistryKey result = key;
            key = null;
            return result;
        }
        finally
        {
            key?.Dispose();
        }
    }

    private static RegistryKey? OpenRegistryChild(RegistryKey parent, string name, RegistryView view)
    {
        const uint openLink = 0x0008;
        const int read = 0x20019;
        int status = RegOpenKeyEx(parent.Handle, name, openLink, read | RegistryViewMask(view), out var handle);
        if (status is 2 or 3)
            return null;
        if (status != 0)
            throw new Win32Exception(status);

        try
        {
            const uint registryLink = 6;
            status = RegQueryValueEx(handle, "SymbolicLinkValue", IntPtr.Zero, out uint type, IntPtr.Zero, IntPtr.Zero);
            if (status is not (0 or 2))
                throw new Win32Exception(status);
            if (status == 0 && type == registryLink)
                throw new IOException("Символьная ссылка реестра пропущена.");

            return RegistryKey.FromHandle(handle, view);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ValidateRegistryTree(RegistryKey key, RegistryView view)
    {
        foreach (string name in key.GetSubKeyNames())
        {
            using var child = OpenRegistryChild(key, name, view);
            if (child is not null)
                ValidateRegistryTree(child, view);
        }
    }

    private static bool DeleteRegistryChild(RegistryKey parent, string name, RegistryView view)
    {
        using var key = OpenRegistryChild(parent, name, view);
        if (key is null)
            return false;

        foreach (string child in key.GetSubKeyNames())
            DeleteRegistryChild(key, child, view);

        int status = RegDeleteKeyEx(parent.Handle, name, RegistryViewMask(view), 0);
        return status switch
        {
            0 => true,
            2 or 3 => false,
            _ => throw new Win32Exception(status)
        };
    }

    private static int RegistryViewMask(RegistryView view) => view switch
    {
        RegistryView.Registry32 => 0x0200,
        RegistryView.Registry64 => 0x0100,
        _ => 0
    };

    private static bool IsScanError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or Win32Exception;

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyEx(
        SafeRegistryHandle key, string subKey, uint options, int desiredAccess, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueEx(
        SafeRegistryHandle key, string valueName, IntPtr reserved, out uint type, IntPtr data, IntPtr size);

    [DllImport("advapi32.dll", EntryPoint = "RegDeleteKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyEx(SafeRegistryHandle key, string subKey, int desiredAccess, uint reserved);
}
