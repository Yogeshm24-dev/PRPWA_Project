using System.Diagnostics;
using System.IO;
using System.Text;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

public sealed class FirmwareFlashService
{
    public string? FindEsptoolPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string arduinoToolsRoot = Path.Combine(localAppData, "Arduino15", "packages", "esp32", "tools", "esptool_py");
        if (Directory.Exists(arduinoToolsRoot))
        {
            string? found = Directory.EnumerateFiles(arduinoToolsRoot, "esptool.exe", SearchOption.AllDirectories)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (found is not null) return found;
        }
        return FindOnPath("esptool.exe");
    }

    public string? FindArduinoCliPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string bundled = Path.Combine(localAppData, "Programs", "Arduino IDE", "resources", "app", "lib", "backend", "resources", "arduino-cli.exe");
        if (File.Exists(bundled)) return bundled;
        return FindOnPath("arduino-cli.exe");
    }

    public string? FindGatewayFirmwarePath()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "esp32-s3-firmware", "esp32_cam_gateway", "esp32_cam_gateway.ino");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    public async Task<string> ProbeHardwareAsync(string portName, IProgress<string>? progress, CancellationToken ct)
    {
        string? esptool = FindEsptoolPath();
        if (esptool is null)
        {
            throw new FileNotFoundException("esptool.exe was not found in Arduino15 packages or PATH.");
        }

        await Task.Delay(350, ct);
        var output = new StringBuilder();
        await RunProcessAsync(esptool, $"--port {portName} chip-id", portName, progress, output, ct);
        await RunProcessAsync(esptool, $"--port {portName} flash-id", portName, progress, output, ct);
        return output.ToString();
    }

    public async Task CompileAndFlashGatewayAsync(
        string portName,
        BoardPreset preset,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string? arduinoCli = FindArduinoCliPath();
        if (arduinoCli is null)
        {
            throw new FileNotFoundException("arduino-cli.exe was not found in Arduino IDE installation or PATH.");
        }

        string? sourceIno = FindGatewayFirmwarePath();
        if (sourceIno is null)
        {
            throw new FileNotFoundException("esp32_cam_gateway.ino was not found.");
        }

        string sourceDir = Path.GetDirectoryName(sourceIno)!;
        const string fqbn = "esp32:esp32:esp32s3:PSRAM=opi,FlashSize=16M,FlashMode=dio,PartitionScheme=huge_app,USBMode=hwcdc,CDCOnBoot=default";
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string buildCacheDir = Path.Combine(localAppData, "LiveCamHost", "arduino-build", preset.Id);
        string expectedStamp = BuildSourceStamp(fqbn, preset.CompilerDefine, sourceDir);
        string stampFile = Path.Combine(buildCacheDir, ".gateway_build_stamp");

        if (Directory.Exists(buildCacheDir))
        {
            string? existingStamp = File.Exists(stampFile) ? await File.ReadAllTextAsync(stampFile, ct) : null;
            if (!string.Equals(existingStamp, expectedStamp, StringComparison.Ordinal))
            {
                try { Directory.Delete(buildCacheDir, recursive: true); } catch { }
            }
        }
        Directory.CreateDirectory(buildCacheDir);

        string tempRoot = Path.Combine(Path.GetTempPath(), "Esp32CamGatewayBuild_" + Guid.NewGuid().ToString("N")[..8]);
        string sketchDir = Path.Combine(tempRoot, "esp32_cam_gateway");
        Directory.CreateDirectory(sketchDir);

        try
        {
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(sketchDir, Path.GetFileName(file)), overwrite: true);
            }

            await File.WriteAllTextAsync(
                Path.Combine(sketchDir, "cam_user_config.h"),
                $"#pragma once\n#define {preset.CompilerDefine}\n",
                ct);

            progress?.Report($"Compiling esp32_cam_gateway ({preset.DisplayName})...");

            var compileOutput = new StringBuilder();
            await RunProcessAsync(
                arduinoCli,
                $"compile --no-color --fqbn {fqbn} --build-path \"{buildCacheDir}\" \"{sketchDir}\"",
                portName,
                progress,
                compileOutput,
                ct);
            await File.WriteAllTextAsync(stampFile, expectedStamp, ct);

            // Allow Windows USB serial driver time to finish releasing the port handle before esptool opens it.
            await Task.Delay(500, ct);
            progress?.Report($"Uploading compiled firmware to {portName}...");

            var uploadOutput = new StringBuilder();
            await RunProcessAsync(
                arduinoCli,
                $"upload --no-color --fqbn {fqbn} --port {portName} --input-dir \"{buildCacheDir}\"",
                portName,
                progress,
                uploadOutput,
                ct);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task RunProcessAsync(
        string exePath,
        string arguments,
        string portName,
        IProgress<string>? progress,
        StringBuilder output,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi };
        var tailLines = new Queue<string>(16);
        object lockObj = new();

        void CaptureLine(string? line)
        {
            if (line is null) return;
            lock (lockObj)
            {
                output.AppendLine(line);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (tailLines.Count >= 12) tailLines.Dequeue();
                    tailLines.Enqueue(line.Trim());
                }
            }
            progress?.Report(line);
        }

        proc.OutputDataReceived += (_, e) => CaptureLine(e.Data);
        proc.ErrorDataReceived += (_, e) => CaptureLine(e.Data);

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            string details;
            lock (lockObj)
            {
                details = string.Join(Environment.NewLine, tailLines);
            }

            string hint = string.Empty;
            if (details.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                details.Contains("PermissionError", StringComparison.OrdinalIgnoreCase) ||
                details.Contains("could not open port", StringComparison.OrdinalIgnoreCase))
            {
                hint = $"\n\nHint: {portName} is currently held open by another program (such as Arduino IDE Serial Monitor). Close it and try again.";
            }

            throw new InvalidOperationException(
                $"{Path.GetFileName(exePath)} exited with code {proc.ExitCode}.\n\n{details}{hint}".Trim());
        }
    }

    private static string? FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string full = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string BuildSourceStamp(string fqbn, string compilerDefine, string sourceDir)
    {
        var sb = new StringBuilder();
        sb.Append("v2|").Append(fqbn).Append('|').Append(compilerDefine);
        foreach (string file in Directory.EnumerateFiles(sourceDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file);
            sb.Append('|').Append(info.Name).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks);
        }
        return sb.ToString();
    }
}
