using System.Text;
using Jalium.UI.Controls.TerminalEmulator;

namespace Jalium.UI.Tests;

public sealed class MacOSPtyProcessTests
{
    [Theory]
    [InlineData(80, 24)]
    [InlineData(117, 43)]
    public async Task TheFirstChildCommandSeesItsInitialDimensions(int columns, int rows)
    {
        using var session = Create("-c \"stty size\"", columns: columns, rows: rows);
        var output = await ReadToEnd(session).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal($"{rows} {columns}", output.Trim());
        await WaitForExit(session);
        Assert.Equal(0, session.GetExitCode());
    }

    [Fact]
    public async Task ShellExecutesWithoutAResumeSignalAndPreservesItsExitCode()
    {
        using var session = Create("-c \"printf __one_pty_started__; exit 7\"");
        var output = await ReadToEnd(session).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Contains("__one_pty_started__", output);
        await WaitForExit(session);
        Assert.Equal(7, session.GetExitCode());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractiveShellUsesItsPrivateDirectoryAndTerminalSize(bool resize)
    {
        var root = Path.Combine(PhysicalTempDirectory(), "one-pty-中文🙂-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var session = Create(workingDirectory: root);
            var reading = ReadToEnd(session);
            if (resize) session.Resize(103, 37);
            session.Write(Encoding.UTF8.GetBytes("stty size; tty; pwd; printf '__one_pty_done__\\n'; exit\n"));
            var output = await reading.WaitAsync(TimeSpan.FromSeconds(4));
            var lines = output.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim()).ToArray();
            Assert.Contains(resize ? "37 103" : "24 80", lines);
            Assert.Contains(Path.GetFullPath(root), lines);
            Assert.Contains(lines, line => line.StartsWith(OperatingSystem.IsMacOS() ? "/dev/tty" : "/dev/pts/", StringComparison.Ordinal));
            Assert.Contains("__one_pty_done__", lines);
            await WaitForExit(session);
            Assert.Equal(0, session.GetExitCode());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DisposingALiveShellReapsItAndIsIdempotent()
    {
        using var session = Create();
        Assert.False(session.HasExited);
        session.Dispose();
        Assert.True(session.HasExited);
        Assert.InRange(session.GetExitCode(), 128, 255);
        session.Dispose();
        Assert.True(session.HasExited);
    }

    [Fact]
    public async Task ExplicitArgumentsAndUnicodeSurviveARealProcessExit()
    {
        using var process = new TerminalProcess();
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new StringBuilder();
        process.OutputReceived += text => output.Append(text);
        process.ProcessExited += code => done.TrySetResult(code);
        // The first read contains only a leading byte. The second ends part-way through an emoji.
        const string run = "printf '\\344'; sleep .1; printf '\\270\\255\\360\\237'; sleep .1; " +
            "printf '\\231\\202'; printf '<%s>' \"$ONE_TEST_LABEL\" \"$@\"; exit 7";
        string[] arguments = ["-c", run, "probe", "", "two words", @"a\b\", "q\"uote", "测试", ""];
        var before = Environment.GetEnvironmentVariable("ONE_TEST_LABEL");
        process.Start("/bin/sh", workingDirectory: PhysicalTempDirectory(), argumentList: arguments,
            environment: new Dictionary<string, string> { ["ONE_TEST_LABEL"] = "本地会话" });
        Assert.Equal(7, await done.Task.WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.Equal("中🙂<本地会话><><two words><a\\b\\><q\"uote><测试><>", output.ToString());
        Assert.Equal(before, Environment.GetEnvironmentVariable("ONE_TEST_LABEL"));
    }

    [Fact]
    public void EnvironmentOverridesArePrivateAndInvalidEntriesAreRejectedBeforeStarting()
    {
        using var process = new TerminalProcess();
        Assert.Throws<ArgumentException>(() => process.Start("/bin/sh", argumentList: ["a\0b"]));
        Assert.Throws<ArgumentException>(() => process.Start("/bin/sh",
            environment: new Dictionary<string, string> { ["a=b"] = "C" }));
        Assert.Throws<ArgumentException>(() => process.Start("/bin/sh",
            environment: new Dictionary<string, string> { ["NAME"] = "C\0D" }));
        Assert.False(process.IsRunning);
        Assert.Null(ConPty.BuildEnvironmentBlock(null));
        var block = ConPty.BuildEnvironmentBlock(new Dictionary<string, string>
        {
            ["ONE_PTY_PROBE"] = "original", ["one_pty_probe"] = "中文=A", ["ONE_PTY_EMPTY"] = ""
        });
        Assert.NotNull(block);
        Assert.True(block.EndsWith("\0\0", StringComparison.Ordinal));
        var entries = block.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("ONE_PTY_PROBE=中文=A", Assert.Single(entries,
            e => e.StartsWith("ONE_PTY_PROBE=", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("ONE_PTY_EMPTY=", entries);
    }

    private static string PhysicalTempDirectory()
    {
        var temp = Path.GetTempPath();
        // Shell pwd and NuGet directory walking return physical macOS paths.
        // Keep fixture identities physical without weakening their assertions.
        if (OperatingSystem.IsMacOS())
        {
            foreach (var alias in new[] { "/var", "/tmp" })
                if (temp.StartsWith(alias + "/", StringComparison.Ordinal)
                    && new DirectoryInfo(alias).ResolveLinkTarget(true)?.FullName == "/private" + alias)
                    return "/private" + temp;
        }
        return temp;
    }

    private static UnixPtySession Create(string? arguments = null, string? workingDirectory = null, int columns = 80, int rows = 24) =>
        Assert.IsType<UnixPtySession>(UnixPty.Create("/bin/sh", arguments, workingDirectory ?? Path.GetTempPath(),
            new Dictionary<string, string> { ["LANG"] = "en_US.UTF-8", ["LC_ALL"] = "en_US.UTF-8" }, columns, rows));

    private static Task<string> ReadToEnd(UnixPtySession session) => Task.Factory.StartNew(() =>
    {
        using var bytes = new MemoryStream();
        while (session.Read() is { } chunk) bytes.Write(chunk);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static async Task WaitForExit(UnixPtySession session)
    {
        var deadline = Environment.TickCount64 + 4000;
        while (!session.HasExited)
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("The owned shell did not exit within four seconds.");
            await Task.Delay(10);
        }
    }
}
