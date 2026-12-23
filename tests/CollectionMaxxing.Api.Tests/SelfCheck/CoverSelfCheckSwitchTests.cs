using System.Diagnostics;

namespace CollectionMaxxing.Api.Tests.SelfCheck;

/// <summary>
/// <c>--self-check-covers</c> through the app's real entry point (#957), as the release workflow runs it: no settings and no
/// database, only the exit code. The failing run is a copy of the app with a native library that cannot load.
/// </summary>
public class CoverSelfCheckSwitchTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task The_app_checks_itself_and_exits_0()
    {
        var (exit, output) = await RunAsync(AppContext.BaseDirectory);

        exit.ShouldBe(0, output);
        output.ShouldContain("cover comparison self-check passed");
    }

    [Fact]
    public async Task The_app_exits_1_when_the_native_library_cannot_load()
    {
        var broken = Directory.CreateTempSubdirectory("cm-selfcheck-");
        try
        {
            CopyApp(AppContext.BaseDirectory, broken.FullName);

            var (exit, output) = await RunAsync(broken.FullName);

            exit.ShouldBe(1, output);
            output.ShouldContain("cover comparison self-check failed");
        }
        finally
        {
            try
            {
                broken.Delete(recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // best effort
            }
        }
    }

    /// <summary>The app's files with every OpenCV native library replaced by bytes that are not a library.</summary>
    private static void CopyApp(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Path.GetFileName(file).Contains("OpenCvSharpExtern", StringComparison.Ordinal))
            {
                File.WriteAllText(target, "not a library");
            }
            else
            {
                File.Copy(file, target);
            }
        }
    }

    private static async Task<(int Exit, string Output)> RunAsync(string appDirectory)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = appDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(appDirectory, "CollectionMaxxing.Api.dll"));
        start.ArgumentList.Add("--self-check-covers");

        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output + await errors);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true); // the process this test started
            }
        }
    }
}
