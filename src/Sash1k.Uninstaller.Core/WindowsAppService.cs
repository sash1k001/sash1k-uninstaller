using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Sash1k.Uninstaller.Core;

public sealed class WindowsAppService
{
    private const string UninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const int UserCancelled = 1223;
    private const int InstallerCancelled = 1602;
    private const int InstallerRestartInitiated = 1641;
    private const int InstallerRestartRequired = 3010;
    private const string PackageEnvironmentVariable = "SASH1K_PACKAGE_FULL_NAME";

    private static readonly HashSet<string> CommandHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "rundll32.exe", "regsvr32.exe",
        "wscript.exe", "cscript.exe", "mshta.exe", "wmic.exe", "msiexec.exe", "reg.exe",
    };

    private const string PowerShellPrelude = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $WarningPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $systemApps = (Join-Path $env:SystemRoot 'SystemApps') + '\'

        function Test-ProtectedPackage($package) {
            return ($package.NonRemovable -or $package.IsFramework -or $package.IsResourcePackage -or
                [string]$package.SignatureKind -eq 'System' -or
                ([string]$package.InstallLocation).StartsWith($systemApps, [StringComparison]::OrdinalIgnoreCase))
        }
        """;

    private const string ListPackagesScript = """
        try {
            $startNames = @{}
            try {
                foreach ($entry in Get-StartApps -ErrorAction Stop) {
                    $family = ($entry.AppID -split '!', 2)
                    if ($family.Count -eq 2 -and $entry.Name -and -not $startNames.ContainsKey($family[0])) {
                        $startNames[$family[0]] = [string]$entry.Name
                    }
                }
            } catch {
                # Package identities still supply fallback names when Start menu entries are unavailable.
            }

            $list = @(
                Get-AppxPackage -PackageTypeFilter Main,Bundle |
                    Group-Object PackageFamilyName |
                    ForEach-Object {
                        $packages = @($_.Group)
                        $versionProperty = @{ Expression = { [version]$_.Version } }
                        $target = $packages | Sort-Object -Property IsBundle,$versionProperty -Descending |
                            Select-Object -First 1
                        $main = $packages | Where-Object { -not $_.IsBundle } |
                            Sort-Object -Property $versionProperty -Descending | Select-Object -First 1
                        $protected = @($packages | Where-Object { Test-ProtectedPackage $_ }).Count -gt 0
                        $displayName = [string]$startNames[$target.PackageFamilyName]
                        if (-not $protected -or $displayName) {
                            [pscustomobject]@{
                                Name = [string]$target.Name
                                DisplayName = $displayName
                                Publisher = [string]$target.Publisher
                                PackageFullName = [string]$target.PackageFullName
                                PackageFamilyName = [string]$target.PackageFamilyName
                                InstallLocation = [string]$main.InstallLocation
                                Protected = $protected
                            }
                        }
                    }
            )
            $json = ConvertTo-Json -InputObject $list -Compress
            [Console]::WriteLine($json)
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            exit 1
        }
        """;

    private const string RemovePackageScript = """
        try {
            $packageName = $env:SASH1K_PACKAGE_FULL_NAME
            $packages = @(Get-AppxPackage -PackageTypeFilter Main,Bundle)
            $target = $packages | Where-Object { $_.PackageFullName -ceq $packageName } | Select-Object -First 1
            if ($null -eq $target) {
                exit 2
            }
            $family = $target.PackageFamilyName
            $related = @($packages | Where-Object { $_.PackageFamilyName -ceq $family })
            if (@($related | Where-Object { Test-ProtectedPackage $_ }).Count -gt 0) {
                exit 3
            }
            Remove-AppxPackage -Package $target.PackageFullName -Confirm:$false -ErrorAction Stop
            $remaining = @(Get-AppxPackage -Name $target.Name -PackageTypeFilter Main,Bundle |
                Where-Object { $_.PackageFamilyName -ceq $family })
            if ($remaining.Count -gt 0) {
                exit 4
            }
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            exit 1
        }
        """;

    public Task<AppListing> GetAppsAsync(AppKind kind, CancellationToken cancellationToken = default) =>
        kind == AppKind.Windows
            ? ListWindowsAppsAsync(cancellationToken)
            : Task.Run(() => ListDesktopApps(cancellationToken), cancellationToken);

    public async Task<UninstallResult> UninstallAsync(InstalledApp app, CancellationToken cancellationToken = default)
    {
        if (!app.CanUninstall)
        {
            return new(false, Message: app.BlockReason ?? "Удаление этого приложения заблокировано.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return app.Kind == AppKind.Windows
                ? await RemoveWindowsAppAsync(app, cancellationToken).ConfigureAwait(false)
                : await RemoveDesktopAppAsync(app, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == UserCancelled)
        {
            return new(false, Cancelled: true, Message: "Удаление отменено.");
        }
        catch (TimeoutException)
        {
            return new(false, Message: "Windows не подтвердила удаление за отведённое время. Обновите список приложений.");
        }
        catch (Exception error) when (IsWindowsAccessError(error) || error is Win32Exception or InvalidOperationException)
        {
            return new(false, Message: $"Не удалось завершить удаление. {error.Message}");
        }
    }

    private static AppListing ListDesktopApps(CancellationToken cancellationToken)
    {
        var apps = new List<InstalledApp>();
        var registrations = new HashSet<(RegistryHive Hive, string Key, string Name, string? Command, string? Location)>();
        var incomplete = false;
        var views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : new[] { RegistryView.Registry32 };

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in views)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var root = baseKey.OpenSubKey(UninstallRoot);
                    if (root is null)
                    {
                        continue;
                    }

                    foreach (var keyName in root.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var entry = root.OpenSubKey(keyName);
                            var address = new RegistryAddress(hive, view, $@"{UninstallRoot}\{keyName}");
                            if (entry is not null && ReadDesktopEntry(entry, address, keyName) is { } app &&
                                registrations.Add((hive, keyName, app.Name, app.UninstallCommand, app.InstallLocation)))
                            {
                                apps.Add(app);
                            }
                        }
                        catch (Exception error) when (IsWindowsAccessError(error))
                        {
                            incomplete = true;
                        }
                    }
                }
                catch (Exception error) when (IsWindowsAccessError(error))
                {
                    incomplete = true;
                }
            }
        }

        return new(SortApps(apps), incomplete ? ["Некоторые записи программ недоступны."] : []);
    }

    private static InstalledApp? ReadDesktopEntry(RegistryKey key, RegistryAddress address, string keyName)
    {
        var name = ReadText(key, "DisplayName");
        if (name is null || key.GetValue("SystemComponent") is 1 || ReadText(key, "ParentKeyName") is not null)
        {
            return null;
        }

        var uninstallCommand = ReadText(key, "UninstallString");
        var isMsi = key.GetValue("WindowsInstaller") is 1 || IsMsiCommand(uninstallCommand);
        var app = new InstalledApp(
            $"desktop:{address.Hive}:{address.View}:{keyName}",
            AppKind.Desktop,
            name,
            ReadText(key, "Publisher") ?? "",
            ReadEstimatedSize(key),
            ReadText(key, "InstallLocation"),
            uninstallCommand,
            isMsi,
            address,
            IconLocation: ReadText(key, "DisplayIcon"));

        var blockReason = key.GetValue("NoRemove") is 1
            ? "Разработчик отключил удаление этой программы."
            : CreateDesktopCommand(app, keyName) is null
                ? "У программы нет поддерживаемой команды удаления."
                : null;
        return app with { CanUninstall = blockReason is null, BlockReason = blockReason };
    }

    private static string? ReadText(RegistryKey key, string name)
    {
        var value = (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static long? ReadEstimatedSize(RegistryKey key)
    {
        var kilobytes = key.GetValue("EstimatedSize") switch
        {
            int value => unchecked((uint)value),
            long value => value,
            _ => 0L,
        };
        return kilobytes > 0 && kilobytes <= long.MaxValue / 1024 ? kilobytes * 1024 : null;
    }

    private static async Task<UninstallResult> RemoveDesktopAppAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        var address = app.UninstallKey;
        if (address is null ||
            address.Hive is not (RegistryHive.CurrentUser or RegistryHive.LocalMachine) ||
            address.View is not (RegistryView.Registry32 or RegistryView.Registry64) ||
            !address.SubKey.StartsWith(UninstallRoot + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, Message: "Запись установленной программы недоступна.");
        }

        var keyName = address.SubKey[(UninstallRoot.Length + 1)..];
        if (keyName.Length == 0 || keyName.Contains('\\'))
        {
            return new(false, Message: "Запись установленной программы недоступна.");
        }

        using var baseKey = RegistryKey.OpenBaseKey(address.Hive, address.View);
        InstalledApp? current;
        using (var entry = baseKey.OpenSubKey(address.SubKey))
        {
            current = entry is null ? null : ReadDesktopEntry(entry, address, keyName);
        }

        if (current is null || !current.CanUninstall || current.Id != app.Id || current.Name != app.Name ||
            current.UninstallCommand != app.UninstallCommand || current.IsMsi != app.IsMsi ||
            current.InstallLocation != app.InstallLocation || current.Publisher != app.Publisher)
        {
            return new(false, Message: "Запись программы изменилась. Обновите список и выберите программу снова.");
        }

        var command = CreateDesktopCommand(current, keyName);
        if (command is null || !File.Exists(command.FileName))
        {
            return new(false, Message: "Файл деинсталлятора не найден.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(command);
        if (process is null)
        {
            return new(false, Message: "Не удалось запустить деинсталлятор программы.");
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var exitCode = process.ExitCode;
        if (exitCode == UserCancelled || (current.IsMsi && exitCode == InstallerCancelled))
        {
            return new(false, Cancelled: true, Message: "Удаление отменено.");
        }

        var restart = current.IsMsi && exitCode is (InstallerRestartInitiated or InstallerRestartRequired);
        if (restart)
        {
            return new(!RegistrationExists(baseKey, address.SubKey), RestartRequired: true,
                Message: "Чтобы завершить удаление программы, перезагрузите компьютер.");
        }

        if (exitCode != 0)
        {
            return new(false, Message: $"Деинсталлятор завершился с кодом {exitCode}.");
        }

        // Some registered launchers exit before the uninstaller they started.
        var elapsed = Stopwatch.StartNew();
        while (RegistrationExists(baseKey, address.SubKey))
        {
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(15))
            {
                return new(false, Message: "Программа всё ещё зарегистрирована. Если окно удаления открыто, дождитесь его завершения и обновите список.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
        }

        return new(true);
    }

    private static bool RegistrationExists(RegistryKey baseKey, string subKey)
    {
        using var entry = baseKey.OpenSubKey(subKey);
        return entry is not null;
    }

    private static ProcessStartInfo? CreateDesktopCommand(InstalledApp app, string keyName)
    {
        if (app.IsMsi)
        {
            if (!Guid.TryParseExact(keyName, "B", out var productCode))
            {
                return null;
            }

            return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                $"/x {productCode:B} /norestart") { UseShellExecute = true };
        }

        if (app.UninstallCommand is null || !TrySplitCommand(app.UninstallCommand, out var fileName, out var arguments))
        {
            return null;
        }

        try
        {
            fileName = Environment.ExpandEnvironmentVariables(fileName);
            if (fileName.Length < 4 || !char.IsAsciiLetter(fileName[0]) || fileName[1] != ':' ||
                fileName[2] is not ('\\' or '/') || fileName.AsSpan(2).Contains(':') ||
                fileName.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }

            var path = Path.GetFullPath(fileName);
            if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                CommandHosts.Contains(Path.GetFileName(path)))
            {
                return null;
            }

            return new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.SystemDirectory,
            };
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsMsiCommand(string? command)
    {
        if (command is null)
        {
            return false;
        }

        if (command.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("msiexec ", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("msiexec\t", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return TrySplitCommand(command, out var executable, out _) &&
            Path.GetFileName(executable).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySplitCommand(string command, out string fileName, out string arguments)
    {
        fileName = "";
        arguments = "";
        if (command.Length == 0 || command.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            return false;
        }

        if (command[0] == '"')
        {
            var endQuote = command.IndexOf('"', 1);
            if (endQuote <= 1 || (endQuote + 1 < command.Length && !char.IsWhiteSpace(command[endQuote + 1])))
            {
                return false;
            }

            fileName = command[1..endQuote];
            arguments = command[(endQuote + 1)..].TrimStart();
            return true;
        }

        // Resolve the complete unquoted executable path before starting it. Windows
        // must never interpret an early whitespace boundary as a different executable.
        var position = 0;
        while (position < command.Length)
        {
            var extension = command.IndexOf(".exe", position, StringComparison.OrdinalIgnoreCase);
            if (extension < 0)
            {
                return false;
            }

            position = extension + 4;
            if (position == command.Length || char.IsWhiteSpace(command[position]))
            {
                fileName = command[..position];
                arguments = command[position..].TrimStart();
                return true;
            }
        }

        return false;
    }

    private static async Task<AppListing> ListWindowsAppsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunPowerShellAsync(ListPackagesScript, null, TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                return new([], [WithDetails("Не удалось получить список приложений Windows.", result.Error)]);
            }

            var packages = JsonSerializer.Deserialize<PackageListingEntry[]>(result.Output) ?? [];
            var apps = packages.Where(package => !string.IsNullOrWhiteSpace(package.Name) &&
                !string.IsNullOrWhiteSpace(package.PackageFullName) && !string.IsNullOrWhiteSpace(package.PackageFamilyName))
                .Select(package => new InstalledApp(
                    $"windows:{package.PackageFamilyName}",
                    AppKind.Windows,
                    string.IsNullOrWhiteSpace(package.DisplayName) ? package.Name : package.DisplayName,
                    GetPublisherName(package.Publisher),
                    InstallLocation: string.IsNullOrWhiteSpace(package.InstallLocation) ? null : package.InstallLocation,
                    PackageFullName: package.PackageFullName,
                    PackageFamilyName: package.PackageFamilyName,
                    CanUninstall: !package.Protected,
                    BlockReason: package.Protected ? "Windows защищает это системное приложение." : null));
            return new(SortApps(apps), []);
        }
        catch (TimeoutException)
        {
            return new([], ["Windows не успела вернуть список приложений. Попробуйте обновить список."]);
        }
        catch (Exception error) when (IsWindowsAccessError(error) || error is Win32Exception or JsonException or InvalidOperationException)
        {
            return new([], [WithDetails("Не удалось получить список приложений Windows.", error.Message)]);
        }
    }

    private static string GetPublisherName(string publisher)
    {
        var match = Regex.Match(publisher, """(?:^|,\s*)O=(?:"([^"]+)"|([^,]+))""");
        if (!match.Success)
        {
            match = Regex.Match(publisher, """(?:^|,\s*)CN=(?:"([^"]+)"|([^,]+))""");
        }

        return match.Success ? (match.Groups[1].Value + match.Groups[2].Value).Trim() : publisher;
    }

    private static async Task<UninstallResult> RemoveWindowsAppAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app.PackageFullName))
        {
            return new(false, Message: "Идентификатор пакета недоступен. Обновите список приложений.");
        }

        var result = await RunPowerShellAsync(RemovePackageScript, app.PackageFullName,
            TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        return result.ExitCode switch
        {
            0 => new(true),
            2 => new(false, Message: "Выбранный пакет изменился или уже удалён. Обновите список приложений."),
            3 => new(false, Message: "Windows защищает это системное приложение."),
            4 => new(false, Message: "После удаления Windows всё ещё показывает установленный пакет из того же семейства."),
            _ => new(false, Message: WithDetails("Windows не удалось удалить приложение.", result.Error)),
        };
    }

    private static async Task<PowerShellResult> RunPowerShellAsync(
        string script, string? packageName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("-NoLogo");
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellPrelude + "\n" + script)));
        if (packageName is not null)
        {
            info.Environment[PackageEnvironmentVariable] = packageName;
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить Windows PowerShell.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var outputTask = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errorTask = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).WaitAsync(deadline.Token).ConfigureAwait(false);
            return new(process.ExitCode, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The PowerShell process may have just exited.
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }
    }

    private static bool IsWindowsAccessError(Exception error) =>
        error is UnauthorizedAccessException or SecurityException or IOException;

    private static InstalledApp[] SortApps(IEnumerable<InstalledApp> apps) =>
        apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string WithDetails(string message, string details)
    {
        var firstLine = details.Trim().Split(['\r', '\n'], 2)[0].Trim();
        if (firstLine.Length > 240)
        {
            firstLine = firstLine[..240] + "…";
        }

        return firstLine.Length == 0 || firstLine == "#< CLIXML" ? message : $"{message} {firstLine}";
    }

    private sealed record PowerShellResult(int ExitCode, string Output, string Error);

    private sealed record PackageListingEntry(
        string Name, string DisplayName, string Publisher, string PackageFullName,
        string PackageFamilyName, string InstallLocation, bool Protected);
}
