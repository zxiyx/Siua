using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Siua.Common;

namespace Siua.Services;

/// <summary>负责应用设置文件的读取、写入与恢复。</summary>
internal sealed class SettingsStorageService
{
    private const string SettingsFileName = "settings.json";
    private const string DataDirectoryPointerFileName = "data-dir.txt";
    private const string ApplicationDirectoryName = "Siua";
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SettingsStorageService(string? storageDirectory)
    {
        StorageDirectory = string.IsNullOrWhiteSpace(storageDirectory)
            ? GetDefaultStorageDirectory()
            : Path.GetFullPath(storageDirectory);
        SettingsFilePath = Path.Combine(StorageDirectory, SettingsFileName);
        Directory.CreateDirectory(StorageDirectory);
    }

    public string StorageDirectory { get; }
    public string SettingsFilePath { get; }
    public string? LastError { get; private set; }
    public Exception? LastException { get; private set; }

    private string BackupFilePath => SettingsFilePath + ".bak";
    private string TemporaryFilePath => SettingsFilePath + ".tmp";

    public SettingsLoadResult Load()
    {
        foreach (var candidate in GetLoadCandidates())
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (TryRead(candidate, out var snapshot))
            {
                var shouldRewrite = !PathsEqual(candidate, SettingsFilePath);
                return new SettingsLoadResult(snapshot, shouldRewrite);
            }

            if (PathsEqual(candidate, SettingsFilePath))
            {
                ArchiveCorruptFile(candidate);
            }
        }

        return new SettingsLoadResult(null, false);
    }

    public async Task SaveAsync(SettingsSnapshot snapshot)
    {
        var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await File.WriteAllTextAsync(
                            TemporaryFilePath,
                            json,
                            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                        .ConfigureAwait(false);

                    if (File.Exists(SettingsFilePath))
                    {
                        File.Replace(TemporaryFilePath, SettingsFilePath, BackupFilePath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(TemporaryFilePath, SettingsFilePath);
                    }

                    LastError = null;
                    LastException = null;
                    break;
                }
                catch (Exception exception) when (
                    attempt == 1 && exception is IOException or UnauthorizedAccessException)
                {
                    // 杀毒软件、同步盘等可能短暂占用文件，稍后重试一次。
                    await Task.Delay(300).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LastError = exception.Message;
                    LastException = exception;
                    WriteSaveErrorLog(exception);
                    break;
                }
            }
        }
        finally
        {
            DeleteTemporaryFile();
            _writeLock.Release();
        }
    }

    private void WriteSaveErrorLog(Exception exception)
    {
        Debug.WriteLine($"Save settings failed: {exception}");
        // 保存失败此前完全静默，落地一份错误便于定位“课程增删不生效”。
        try
        {
            File.AppendAllText(
                Path.Combine(StorageDirectory, "settings-save-error.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {exception}\n",
                new UTF8Encoding(false));
        }
        catch
        {
            // 记录失败不应再掩盖原始错误。
        }
    }

    private IEnumerable<string> GetLoadCandidates()
    {
        return new[]
        {
            SettingsFilePath,
            TemporaryFilePath,
            BackupFilePath,
            Path.Combine(Directory.GetCurrentDirectory(), SettingsFileName),
            Path.Combine(AppContext.BaseDirectory, SettingsFileName)
        }.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryRead(string path, out SettingsSnapshot? snapshot)
    {
        try
        {
            snapshot = JsonConvert.DeserializeObject<SettingsSnapshot>(
                File.ReadAllText(path, Encoding.UTF8));
            return snapshot is not null;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Load settings failed from '{path}': {exception}");
            snapshot = null;
            return false;
        }
    }

    private static void ArchiveCorruptFile(string path)
    {
        try
        {
            var archivePath = Path.Combine(
                Path.GetDirectoryName(path)!,
                $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(path, archivePath, overwrite: true);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Archive corrupt settings failed: {exception}");
        }
    }

    private void DeleteTemporaryFile()
    {
        try
        {
            if (File.Exists(TemporaryFilePath))
            {
                File.Delete(TemporaryFilePath);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Delete temporary settings failed: {exception}");
        }
    }

    private static bool PathsEqual(string left, string right) =>
        Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    public static string BootstrapDirectory
    {
        get
        {
            var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrWhiteSpace(localApplicationData)
                ? AppContext.BaseDirectory
                : localApplicationData;
            return Path.Combine(root, ApplicationDirectoryName);
        }
    }

    public static bool TrySetCustomDataDirectory(string targetDirectory, string? currentSettingsFile, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            error = "数据目录路径不能为空";
            return false;
        }

        try
        {
            string fullTarget = Path.GetFullPath(targetDirectory.Trim());
            Directory.CreateDirectory(fullTarget);

            Directory.CreateDirectory(BootstrapDirectory);
            string pointerPath = Path.Combine(BootstrapDirectory, DataDirectoryPointerFileName);
            string defaultDir = Path.GetFullPath(BootstrapDirectory);
            if (PathsEqual(fullTarget, defaultDir))
            {
                if (File.Exists(pointerPath))
                    File.Delete(pointerPath);
            }
            else
            {
                File.WriteAllText(pointerPath, fullTarget, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            string targetSettings = Path.Combine(fullTarget, SettingsFileName);
            if (!File.Exists(targetSettings) &&
                !string.IsNullOrWhiteSpace(currentSettingsFile) &&
                File.Exists(currentSettingsFile))
            {
                File.Copy(currentSettingsFile, targetSettings, overwrite: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string GetDefaultStorageDirectory()
    {
        string bootstrap = BootstrapDirectory;
        try
        {
            string pointerPath = Path.Combine(bootstrap, DataDirectoryPointerFileName);
            if (File.Exists(pointerPath))
            {
                string? configured = File.ReadAllText(pointerPath, Encoding.UTF8).Trim();
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    string full = Path.GetFullPath(configured);
                    Directory.CreateDirectory(full);
                    return full;
                }
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Failed to resolve custom data directory: {exception}");
        }

        return bootstrap;
    }
}
