using System.Diagnostics;
using System.IO;

namespace CyberTelemetry.Services;

public static class CodexExecutableLocator
{
    public static string Find(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        var environmentPath = Environment.GetEnvironmentVariable("CODEX_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(environmentPath) && File.Exists(environmentPath))
        {
            return environmentPath!;
        }

        var editorPath = FindInEditorExtensions();
        if (editorPath is not null)
        {
            return editorPath;
        }

        var pathCandidate = FindOnPath();
        if (pathCandidate is not null)
        {
            return pathCandidate;
        }

        var runningPath = FindFromRunningProcess();
        if (runningPath is not null)
        {
            return runningPath;
        }

        var packageCandidate = FindInDesktopPackage();
        return packageCandidate ?? "codex.exe";
    }

    private static string? FindFromRunningProcess()
    {
        foreach (var process in Process.GetProcessesByName("codex"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) &&
                    path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(path))
                {
                    return path;
                }
            }
            catch
            {
                // 某些受保护进程不允许读取模块路径，继续尝试其他来源。
            }
            finally
            {
                process.Dispose();
            }
        }

        return null;
    }

    private static string? FindInEditorExtensions()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var extensionRoots = new[]
        {
            Path.Combine(userProfile, ".vscode", "extensions"),
            Path.Combine(userProfile, ".cursor", "extensions"),
            Path.Combine(userProfile, ".windsurf", "extensions")
        };

        foreach (var root in extensionRoots)
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                var candidate = Directory.EnumerateDirectories(root, "openai.chatgpt-*")
                    .Select(path => Path.Combine(path, "bin", "windows-x86_64", "codex.exe"))
                    .Where(File.Exists)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (candidate is not null)
                {
                    return candidate;
                }
            }
            catch
            {
                // 编辑器扩展目录不可访问时继续尝试其他来源。
            }
        }

        return null;
    }

    private static string? FindOnPath()
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), "codex.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // PATH 中可能包含无效目录，忽略即可。
            }
        }

        return null;
    }

    private static string? FindInDesktopPackage()
    {
        var windowsApps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "WindowsApps");

        try
        {
            return Directory.EnumerateDirectories(windowsApps, "OpenAI.Codex_*_x64__*")
                .Select(path => Path.Combine(path, "app", "resources", "codex.exe"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
