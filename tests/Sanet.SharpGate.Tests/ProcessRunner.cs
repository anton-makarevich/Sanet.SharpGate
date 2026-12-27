using System.Diagnostics;

namespace Sanet.SharpGate.Tests;

internal static class ProcessRunner
{
    public static (int ExitCode, string Output) Run(
        string workingDirectory,
        string file,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }

    public static void RunGit(string workingDirectory, params string[] arguments)
    {
        var (exitCode, output) = Run(workingDirectory, "git", arguments);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {output}");
        }
    }

    public static void InitializeRepository(string root)
    {
        RunGit(root, "init", "--quiet", "-b", "main");
        RunGit(root, "config", "user.email", "sharpgate@example.invalid");
        RunGit(root, "config", "user.name", "SharpGate Tests");
        RunGit(root, "config", "commit.gpgsign", "false");
    }

    public static void CommitAll(string root, string message)
    {
        RunGit(root, "add", "--all");
        RunGit(root, "commit", "--quiet", "--message", message);
    }
}
