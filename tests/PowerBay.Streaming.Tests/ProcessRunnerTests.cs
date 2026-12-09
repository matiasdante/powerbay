using PowerBay.Streaming;

namespace PowerBay.Streaming.Tests;

/// <summary>Sale de "tras instalar, yt-dlp no andaba hasta reabrir la app": el proceso hijo no puede depender de lo que heredó ni de cuándo apareció el .exe.</summary>
public class ProcessRunnerTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public async Task ChildRunsInTheExecutablesFolderNotInTheInheritedOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (code, so, _) = await new ProcessRunner().RunAsync(Cmd, ["/c", "cd"], CancellationToken.None);
        Assert.Equal(0, code);
        Assert.Equal(Environment.SystemDirectory, so.Trim(), ignoreCase: true);
    }

    [Fact]
    public async Task WaitsForAnExecutableThatAppearsAFewSecondsLater()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "pb-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "yt-dlp.exe");
        try
        {
            var late = Task.Run(async () => { await Task.Delay(700); File.Copy(Cmd, exe); });   // el instalador termina de copiarlo con la app ya abierta
            var (code, _, _) = await new ProcessRunner().RunAsync(exe, ["/c", "exit 0"], CancellationToken.None);
            await late;
            Assert.Equal(0, code);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* en uso: lo limpia el sistema */ } }
    }

    [Fact]
    public async Task GivesUpWhenTheExecutableNeverShowsUp()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            new ProcessRunner().RunAsync(Path.Combine(Path.GetTempPath(), "no-existe-" + Guid.NewGuid().ToString("N") + ".exe"), [], CancellationToken.None));
    }
}
