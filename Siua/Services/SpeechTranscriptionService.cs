using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Playwright;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Siua.Common;
using Siua.Interfaces;

namespace Siua.Services;

/// <summary>安装并使用本地 faster-whisper；音频转写只在本机执行，不调用答题 AI 的密钥。</summary>
public sealed class SpeechTranscriptionService : IDisposable
{
    private const string LogSource = "听力";
    private const string ModelDirectoryName = "faster-whisper-large-v3-turbo";
    private readonly GlobalSettings _settings;
    private readonly ILogService _logService;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private bool _disposed;

    public SpeechTranscriptionService(GlobalSettings settings, ILogService logService)
    {
        _settings = settings;
        _logService = logService;
    }

    public bool IsReady => File.Exists(PythonPath) && File.Exists(ModelFilePath);
    public string? ErrorMessage { get; private set; }

    private string RuntimeDirectory => Path.Combine(_settings.UserDataDir, "SpeechRuntime");
    private string PythonPath => Path.Combine(RuntimeDirectory, "Scripts", "python.exe");
    private string ModelFilePath => Path.Combine(_settings.UserDataDir, "Models", ModelDirectoryName, "model.bin");
    private string CacheDirectory => Path.Combine(_settings.UserDataDir, "AudioTranscripts");

    public async Task<bool> InstallAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsReady)
            {
                _logService.AddLog(LogLevel.Info, LogSource, "本地语音转写环境和模型已就绪，无需重复安装");
                ErrorMessage = null;
                return true;
            }

            Directory.CreateDirectory(_settings.UserDataDir);
            var scriptPath = Path.Combine(Path.GetTempPath(), $"Siua-Speech-{Guid.NewGuid():N}.ps1");
            try
            {
                await using (var source = typeof(SpeechTranscriptionService).Assembly
                    .GetManifestResourceStream("Siua.InstallSpeechTranscription.ps1")
                    ?? throw new FileNotFoundException("内置听力环境安装脚本缺失。"))
                await using (var target = File.Create(scriptPath))
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);

                _logService.AddLog(LogLevel.Info, LogSource,
                    "首次使用听力答题：正在安装本地转写环境和英语模型（约 1.6GB），安装只需一次");
                var info = CreateHiddenProcess(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe"));
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    scriptPath, "-InstallDirectory", _settings.UserDataDir,
                    "-ScriptsDirectory", Path.Combine(AppContext.BaseDirectory, "Scripts"), "-NoUserPath" })
                    info.ArgumentList.Add(argument);
                using var process = new Process { StartInfo = info };
                process.Start();
                var output = RelayOutputAsync(process.StandardOutput);
                var error = RelayOutputAsync(process.StandardError);
                try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
                catch
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    throw;
                }
                finally { await Task.WhenAll(output, error).ConfigureAwait(false); }
                if (process.ExitCode != 0 || !IsReady)
                {
                    ErrorMessage = "听力环境安装未完成，请检查 Log 文件夹的 Speech-install 日志后重试";
                    _logService.AddLog(LogLevel.Error, LogSource, ErrorMessage);
                    return false;
                }

                ErrorMessage = null;
                _logService.AddLog(LogLevel.Info, LogSource, "听力环境安装完成，之后可直接转写课程音频");
                return true;
            }
            finally { if (File.Exists(scriptPath)) File.Delete(scriptPath); }
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = "听力环境安装已取消";
            _logService.AddLog(LogLevel.Info, LogSource, ErrorMessage);
            return false;
        }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
            _logService.AddLog(LogLevel.Error, LogSource, $"听力环境安装失败：{exception}");
            return false;
        }
        finally { _operationLock.Release(); }
    }

    public async Task<string?> TranscribeAsync(byte[] audio, string extension,
        CancellationToken cancellationToken = default)
    {
        if (!IsReady)
        {
            ErrorMessage = "本地听力环境尚未安装";
            _logService.AddLog(LogLevel.Error, LogSource,
                "检测到听力音频，但本地转写环境未安装。请回到开始页点击“听力环境 → 安装”后再启动；本次不会提交答题");
            return null;
        }

        Directory.CreateDirectory(CacheDirectory);
        var hash = Convert.ToHexString(SHA256.HashData(audio));
        var cachePath = Path.Combine(CacheDirectory, hash + ".txt");
        if (File.Exists(cachePath))
        {
            _logService.AddLog(LogLevel.Info, LogSource, "使用该音频已缓存的本地转写结果");
            return await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
        }

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(cachePath))
                return await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);

            var safeExtension = "." + new string((extension ?? "mp3").Where(char.IsLetterOrDigit).Take(8).ToArray());
            if (safeExtension == ".") safeExtension = ".mp3";
            var audioPath = Path.Combine(CacheDirectory, hash + safeExtension);
            await File.WriteAllBytesAsync(audioPath, audio, cancellationToken).ConfigureAwait(false);

            var scriptPath = Path.Combine(AppContext.BaseDirectory, "Scripts", "transcribe_audio.py");
            if (!File.Exists(scriptPath)) throw new FileNotFoundException("语音转写脚本缺失。");
            var modelDirectory = Path.GetDirectoryName(ModelFilePath)!;
            var info = CreateHiddenProcess(PythonPath);
            foreach (var argument in new[] { "-I", "-X", "utf8", scriptPath, audioPath, modelDirectory })
                info.ArgumentList.Add(argument);
            info.Environment["HF_HUB_OFFLINE"] = "1";
            info.Environment["TRANSFORMERS_OFFLINE"] = "1";

            _logService.AddLog(LogLevel.Info, LogSource, "正在本地转写听力音频；长音频需要一些时间，请保持软件运行");
            using var process = new Process { StartInfo = info };
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            if (process.ExitCode != 0)
            {
                var detail = (await error.ConfigureAwait(false)).Trim();
                if (detail.Length > 1500) detail = detail[^1500..];
                throw new InvalidOperationException("本地转写进程失败：" + detail);
            }

            var json = await output.ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var text = document.RootElement.GetProperty("text").GetString()?.Trim() ?? string.Empty;
            if (text.Length == 0) throw new InvalidOperationException("本地转写没有识别到语音内容。");
            await File.WriteAllTextAsync(cachePath, text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            try { File.Delete(audioPath); } catch (IOException) { }
            _logService.AddLog(LogLevel.Info, LogSource, $"听力音频转写完成（{text.Length} 字符），将作为答题依据");
            return text;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ErrorMessage = exception.Message;
            _logService.AddLog(LogLevel.Error, LogSource,
                $"听力音频转写失败，已停止答题且不会提交：{exception.Message}");
            return null;
        }
        finally { _operationLock.Release(); }
    }

    public async Task<byte[]?> DownloadAudioAsync(IAPIRequestContext request, string url,
        string referer, CancellationToken cancellationToken)
    {
        try
        {
            var absoluteUrl = new Uri(new Uri(referer), url).ToString();
            var response = await request.GetAsync(absoluteUrl, new APIRequestContextOptions
            {
                Headers = new Dictionary<string, string> { ["Referer"] = referer },
                Timeout = 300_000
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!response.Ok)
            {
                _logService.AddLog(LogLevel.Error, LogSource,
                    $"听力音频下载失败（HTTP {response.Status}），不会提交答题");
                return null;
            }
            return await response.BodyAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            _logService.AddLog(LogLevel.Error, LogSource, $"听力音频下载失败：{exception.Message}");
            return null;
        }
    }

    private static ProcessStartInfo CreateHiddenProcess(string executable) => new()
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    private async Task RelayOutputAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            if (!string.IsNullOrWhiteSpace(line))
                _logService.AddLog(LogLevel.Info, LogSource, line);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _operationLock.Dispose();
    }
}
