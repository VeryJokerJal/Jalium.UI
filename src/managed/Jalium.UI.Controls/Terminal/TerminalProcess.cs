using System.Text;

namespace Jalium.UI.Controls.TerminalEmulator;

/// <summary>
/// Manages a shell child process using Windows ConPTY or a POSIX pty.
/// </summary>
internal class TerminalProcess : IDisposable
{
    private static bool SupportsUnixPty =>
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();

    internal static bool IsSupported => OperatingSystem.IsWindows() || SupportsUnixPty;

    #region Fields

    /// <summary>
    /// Active pty session: ConPTY on Windows, POSIX pty on Linux/Unix.
    /// </summary>
    private IPtySession? _session;

    /// <summary>
    /// Whether the process is currently running.
    /// </summary>
    private bool _isRunning;

    /// <summary>
    /// Cancellation source for the output reading loop.
    /// </summary>
    private CancellationTokenSource? _cts;

    /// <summary>
    /// The output reading task.
    /// </summary>
    private Task? _readTask;

    /// <summary>
    /// The process exit monitor task.
    /// </summary>
    private Task? _exitMonitorTask;

    /// <summary>
    /// Whether this instance has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Character encoding for shell I/O. Defaults to UTF-8.
    /// </summary>
    private Encoding _encoding = Encoding.UTF8;

    #endregion

    #region Events

    /// <summary>
    /// Fired when data is received from the process.
    /// The string contains ANSI escape sequences from the pseudo console.
    /// This event is raised on a background thread.
    /// </summary>
    public event Action<string>? OutputReceived;

    /// <summary>
    /// Fired when the process exits.
    /// This event is raised on a background thread.
    /// </summary>
    public event Action<int>? ProcessExited;

    #endregion

    #region Properties

    /// <summary>
    /// Gets whether the process is currently running.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// Gets or sets the character encoding used to decode shell output and
    /// encode input. Defaults to UTF-8. Takes effect on the next <see cref="Start"/>.
    /// </summary>
    public Encoding Encoding
    {
        get => _encoding;
        set => _encoding = value ?? Encoding.UTF8;
    }

    #endregion

    #region Start / Stop

    /// <summary>
    /// Starts a shell process with a ConPTY pseudo console.
    /// </summary>
    /// <param name="shell">The shell executable path.</param>
    /// <param name="arguments">Optional command-line arguments.</param>
    /// <param name="workingDirectory">The initial working directory.</param>
    /// <param name="environment">Optional per-process environment overrides.</param>
    /// <param name="columns">Terminal width in columns.</param>
    /// <param name="rows">Terminal height in rows.</param>
    /// <param name="argumentList">Explicit arguments without shell quoting, including empty strings.</param>
    public void Start(string shell, string? arguments = null, string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null, int columns = 80, int rows = 24,
        IReadOnlyList<string>? argumentList = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shell);
        if (shell.Contains('\0') || workingDirectory?.Contains('\0') == true || arguments?.Contains('\0') == true ||
            argumentList?.Any(value => value == null || value.Contains('\0')) == true)
            throw new ArgumentException("Terminal paths and arguments must not contain a null character.");
        if (environment != null)
            foreach (var (key, value) in environment)
                if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0') || value == null || value.Contains('\0'))
                    throw new ArgumentException("Invalid terminal environment variable.", nameof(environment));

        Stop();

        string? workDir = workingDirectory;
        if (string.IsNullOrEmpty(workDir))
            workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            // Build command line
            string commandLine = Window.QuoteCommandLineArgument(shell);
            if (argumentList != null)
            {
                foreach (var argument in argumentList)
                    commandLine += " " + Window.QuoteCommandLineArgument(argument);
            }
            else if (!string.IsNullOrEmpty(arguments))
                commandLine += " " + arguments;

            var conPty = ConPty.Create(commandLine, workDir, (short)columns, (short)rows, environment);
            if (conPty == null)
                throw new InvalidOperationException("Failed to create ConPTY pseudo console. Ensure Windows 10 1809 or later.");

            _session = new ConPtySessionAdapter(conPty);
        }
        else if (SupportsUnixPty)
        {
            _session = UnixPty.Create(shell, arguments, workDir!, environment, columns, rows, argumentList)
                ?? throw new InvalidOperationException(
                    $"Failed to create a POSIX pseudo terminal for '{shell}'. " +
                    "Verify the shell exists and /dev/pts is mounted.");
        }
        else
        {
            throw new PlatformNotSupportedException(
                "The Terminal control requires ConPTY (Windows) or a POSIX pty (Linux/Unix).");
        }

        _isRunning = true;
        _cts = new CancellationTokenSource();

        // Fresh decoder per session so leftover bytes from a previous shell can
        // never bleed into the new one.
        var decoder = _encoding.GetDecoder();
        var session = _session;

        // A pty read blocks until output arrives or the session is closed. Keep
        // that wait off the shared ThreadPool so output delivery cannot stall
        // behind unrelated blocking work in the host process.
        var readCancellationToken = _cts.Token;
        _readTask = Task.Factory.StartNew(
            () => ReadOutputLoop(session, decoder, readCancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

        // Monitor process exit
        var reader = _readTask;
        _exitMonitorTask = Task.Run(() => MonitorProcessExit(session, reader, readCancellationToken));
    }

    /// <summary>
    /// Stops the current shell process.
    /// </summary>
    public void Stop()
    {
        if (_session == null) return;

        _isRunning = false;
        _cts?.Cancel();

        try
        {
            if (!_session.HasExited)
            {
                _session.Kill();
            }
        }
        catch
        {
            // Process may already be gone
        }

        _session.Dispose();
        _session = null;
        _cts?.Dispose();
        _cts = null;
    }

    #endregion

    #region I/O

    /// <summary>
    /// Writes a string to the pseudo console input.
    /// </summary>
    public void WriteInput(string data)
    {
        if (_session == null || _session.HasExited) return;

        try
        {
            byte[] bytes = _encoding.GetBytes(data);
            _session.Write(bytes);
        }
        catch
        {
            // Pipe may be closed
        }
    }

    /// <summary>
    /// Writes raw bytes to the pseudo console input.
    /// </summary>
    public void WriteInput(byte[] data)
    {
        if (_session == null || _session.HasExited) return;

        try
        {
            _session.Write(data);
        }
        catch
        {
            // Pipe may be closed
        }
    }

    /// <summary>
    /// Sends Ctrl+C to the process via the pseudo console.
    /// </summary>
    public void SendBreak()
    {
        WriteInput("\x03"); // ETX
    }

    /// <summary>
    /// Resizes the pseudo console.
    /// </summary>
    public void NotifyResize(int columns, int rows)
    {
        _session?.Resize(columns, rows);
    }

    #endregion

    #region Output Reading

    private void ReadOutputLoop(IPtySession session, Decoder decoder, CancellationToken ct)
    {
        var chars = new char[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[]? data = session.Read();
                if (data == null) break;
                if (data.Length == 0 || ct.IsCancellationRequested) continue;
                int charCount = decoder.GetCharCount(data, 0, data.Length, flush: false);
                if (chars.Length < charCount) chars = new char[charCount];
                // Even an incomplete UTF-8 prefix yielding zero chars must enter the decoder.
                var written = decoder.GetChars(data, 0, data.Length, chars, 0, flush: false);
                if (written != 0) OutputReceived?.Invoke(new string(chars, 0, written));
            }
        }
        catch when (ct.IsCancellationRequested)
        {
            // Expected on cancellation
        }
        catch
        {
            // Pipe closed or other error
        }
    }

    #endregion

    #region Process Exit Monitoring

    private async Task MonitorProcessExit(IPtySession session, Task reader, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !session.HasExited)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            // Schedule the last chunk before announcing exit. A descendant may retain the slave PTY.
            if (!reader.IsCompleted && !OperatingSystem.IsWindows())
                await Task.WhenAny(reader, Task.Delay(250, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !ReferenceEquals(_session, session)) return;
        _isRunning = false;
        int exitCode = session.GetExitCode();
        ProcessExited?.Invoke(exitCode);
    }

    #endregion

    #region IDisposable

    /// <summary>
    /// Disposes the process and releases all resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    #endregion
}
