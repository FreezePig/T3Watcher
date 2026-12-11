using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace T3Watcher;

internal sealed class PortableUpdate : IDisposable
{
    private const string StagePrefix = ".t3watcher-update-";
    private const string PackageFile = "package.zip";
    private const string NextFile = "next.exe";
    private const string PreviousFile = "previous.exe";
    private const string WorkerFile = "T3Watcher.Updater.exe";
    private const string ReadyFile = "ready";
    private const string ApplyArgument = "--apply-release-update";
    private const string FinishArgument = "--finish-release-update";
    private readonly string target;
    private readonly string stage;
    private bool handedOff;

    internal static bool IsSupported { get; } = RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        typeof(PortableUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(attribute => attribute.Key == "T3WatcherPortable" && attribute.Value == "true");

    internal PortableUpdate()
    {
        target = Environment.ProcessPath ?? throw new IOException("无法找到当前运行的 T3Watcher。");
        stage = Path.Combine(Path.GetDirectoryName(target)!, StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
    }

    internal async Task PrepareAsync(GitHubReleaseUpdate service, GitHubReleaseAsset asset, Version version,
        IProgress<int> progress, CancellationToken cancellationToken)
    {
        var package = Path.Combine(stage, PackageFile);
        await service.DownloadAsync(asset, package, progress, cancellationToken).ConfigureAwait(false);
        var executable = Path.Combine(stage, NextFile);

        using (var zip = ZipFile.OpenRead(package))
        {
            string nestedName = asset.Name[..^4] + "/T3Watcher.exe";
            var matches = zip.Entries.Where(entry => entry.FullName == "T3Watcher.exe" || entry.FullName == nestedName)
                .Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Length is <= 0 or > GitHubReleaseUpdate.MaximumPackageSize)
                throw new InvalidDataException("更新包中没有唯一的 T3Watcher 程序。");
            using var input = matches[0].Open();
            await GitHubReleaseUpdate.CopyExactAsync(input, executable, matches[0].Length, null, cancellationToken)
                .ConfigureAwait(false);
        }

        VerifyExecutable(executable, version);
        File.Delete(package);
        cancellationToken.ThrowIfCancellationRequested();
        File.Copy(target, Path.Combine(stage, WorkerFile));
    }

    private static void VerifyExecutable(string path, Version version)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var info = FileVersionInfo.GetVersionInfo(path);
        var fileVersion = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || !pe.PEHeaders.IsExe || info.ProductName != "T3Watcher" ||
            GitHubReleaseUpdate.FormatVersion(version) != GitHubReleaseUpdate.FormatVersion(fileVersion))
            throw new InvalidDataException("更新包中的程序与发布版本不符。");
    }

    internal void Start()
    {
        using var current = Process.GetCurrentProcess();
        using var worker = Launch(Path.Combine(stage, WorkerFile), ApplyArgument,
            Number(current.Id), Number(current.StartTime.ToUniversalTime().Ticks), Path.GetFileName(target));
        if (worker.WaitForExit(250)) throw new IOException("无法启动更新程序。");
        handedOff = true;
    }

    internal static bool TryApply(string[] args, out string? error)
    {
        error = null;
        if (args.Length == 0 || args[0] != ApplyArgument) return false;
        var worker = Environment.ProcessPath;
        if (worker is null || Path.GetFileName(worker) != WorkerFile ||
            Path.GetDirectoryName(worker) is not { } stagePath ||
            !IsStageName(Path.GetFileName(stagePath)) ||
            args is not [ApplyArgument, var processId, var startTime, var fileName] ||
            !TryProcess(processId, startTime, out int id, out long ticks) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "无法识别更新程序的安装位置。";
            return true;
        }

        error = Apply(stagePath, fileName, id, ticks);
        return true;
    }

    private static string? Apply(string stage, string fileName, int id, long ticks)
    {
        var target = Path.Combine(Path.GetDirectoryName(stage)!, fileName);
        var backup = Path.Combine(stage, PreviousFile);
        var ready = Path.Combine(stage, ReadyFile);
        bool previousExited = false;
        try
        {
            WaitForExit(id, ticks, 45_000);
            previousExited = true;
            File.Replace(Path.Combine(stage, NextFile), target, backup);

            using var updated = Restart(target, stage);
            for (int attempts = 0; attempts < 300 && !File.Exists(ready); attempts++)
            {
                if (updated.WaitForExit(100) && !File.Exists(ready))
                    throw new IOException("新版 T3Watcher 启动失败。");
            }
            return null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or Win32Exception)
        {
            if (!previousExited) return "旧版 T3Watcher 仍在运行，更新稍后可以重试。";
            try
            {
                if (File.Exists(backup))
                {
                    if (File.Exists(target)) File.Replace(backup, target, null);
                    else File.Move(backup, target);
                }
                using var restarted = Restart(target, stage);
                return "更新安装失败，已重新启动旧版 T3Watcher。\n\n" + failure.Message;
            }
            catch (Exception restartFailure) when (restartFailure is IOException or UnauthorizedAccessException or Win32Exception)
            {
                return $"更新安装未完成。可在以下目录找到更新文件或旧版备份。\n\n{stage}";
            }
        }
    }

    private static Process Restart(string target, string stage)
    {
        using var worker = Process.GetCurrentProcess();
        return Launch(target, FinishArgument, Path.GetFileName(stage),
            Number(worker.Id), Number(worker.StartTime.ToUniversalTime().Ticks));
    }

    private static Process Launch(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("无法启动 T3Watcher。");
    }

    internal static void Finish(string[] args)
    {
        if (args is not [FinishArgument, var name, var workerId, var workerTime] || !IsStageName(name) ||
            !TryProcess(workerId, workerTime, out int id, out long ticks) || Environment.ProcessPath is not { } path)
            return;

        var stage = Path.Combine(Path.GetDirectoryName(path)!, name);
        if (!Directory.Exists(stage)) return;
        try
        {
            if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0) return;
            File.WriteAllText(Path.Combine(stage, ReadyFile), "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

        _ = Task.Run(() =>
        {
            try { WaitForExit(id, ticks, 60_000); }
            catch (Exception error) when (error is IOException or Win32Exception) { return; }
            RemoveStage(stage);
        });
    }

    private static bool IsStageName(string name) => name.StartsWith(StagePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(StagePrefix.Length), "N", out _);

    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static bool TryProcess(string idText, string timeText, out int id, out long ticks)
    {
        bool hasId = int.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out id);
        return long.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out ticks) && hasId && id > 0 && ticks > 0;
    }

    private static void WaitForExit(int id, long ticks, int timeout)
    {
        Process process;
        try { process = Process.GetProcessById(id); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try
            {
                if (process.StartTime.ToUniversalTime().Ticks == ticks && !process.WaitForExit(timeout))
                    throw new IOException("等待旧进程退出超时。");
            }
            catch (InvalidOperationException) { }
        }
    }

    private static void RemoveStage(string directory)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in new[] { WorkerFile, NextFile, PackageFile, ReadyFile, PreviousFile })
                File.Delete(Path.Combine(directory, file));
            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (!handedOff) RemoveStage(stage);
    }
}
