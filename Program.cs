using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OutputLogger;

internal static class Program
{
    [STAThread]
    static void Main()
    {
// ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

public sealed class MainForm : Form
{
    private readonly TextBox _pathBox = new() { Dock = DockStyle.Fill };
    private readonly Button _browseButton = new() { Text = "Browse" };
    private readonly CheckBox _captureCheck = new()
    {
        Text = "Capture OutputDebugString (DBWIN, no freeze)",
        AutoSize = true,
        Checked = true
    };
    private readonly Button _startButton = new() { Text = "Launch", Width = 110 };
    private readonly Button _captureButton = new() { Text = "Start capture", Width = 120 };
    private readonly RichTextBox _logBox = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        WordWrap = false,
        ScrollBars = RichTextBoxScrollBars.Vertical
    };

    private Process? _process;
    private CancellationTokenSource? _cts;
    private bool _closingOrExiting;
    private bool _captureRunning;
    private DBWinCapture? _dbwin;

    public MainForm()
    {
        Text = "OutputLogger";
        Width = 1040;
        Height = 720;
        StartPosition = FormStartPosition.CenterScreen;

        var topPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 2,
            Padding = new Padding(8)
        };

        topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        topPanel.Controls.Add(_pathBox, 0, 0);
        topPanel.Controls.Add(_browseButton, 1, 0);
        topPanel.Controls.Add(_startButton, 2, 0);
        topPanel.Controls.Add(_captureButton, 3, 0);

        topPanel.SetColumnSpan(_captureCheck, 4);
        topPanel.Controls.Add(_captureCheck, 0, 1);

        Controls.Add(_logBox);
        Controls.Add(topPanel);

        _browseButton.Click += BrowseButton_Click;
        _startButton.Click += StartButton_Click;
        _captureButton.Click += CaptureButton_Click;
        FormClosing += MainForm_FormClosing;

        AppendLog("Type a path or a program name in the same folder, then click Launch.");
        AppendLog("DBWIN capture can be started before or after launching the child process.");
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*",
            Title = "Choose an executable"
        };

        if (ofd.ShowDialog(this) == DialogResult.OK)
            _pathBox.Text = ofd.FileName;
    }

    private async void StartButton_Click(object? sender, EventArgs e)
    {
        if (_process is not null)
        {
            MessageBox.Show(this, "A process is already running.", "Already running",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string exePath;
        try
        {
            exePath = ResolveExecutablePath(_pathBox.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Invalid path",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _cts = new CancellationTokenSource();
        _startButton.Enabled = false;
        _browseButton.Enabled = false;
        _pathBox.Enabled = false;
        _captureButton.Enabled = true;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        _process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        _process.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
                AppendLog("[stdout] " + args.Data);
        };

        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
                AppendLog("[stderr] " + args.Data);
        };

        _process.Exited += (_, _) =>
        {
            if (_closingOrExiting) return;
            _closingOrExiting = true;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    AppendLog("[system] Child process exited.");
                    Close();
                }));
            }
            catch
            {
            }
        };

        try
        {
            AppendLog($"[system] Starting: {exePath}");

            if (!_process.Start())
                throw new InvalidOperationException("Process.Start returned false.");

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            if (_captureCheck.Checked)
                StartDbWinCapture();
            else
                AppendLog("[system] DBWIN capture disabled.");
        }
        catch (Exception ex)
        {
            AppendLog("[system] Failed to start process: " + ex.Message);
            CleanupAfterFailure();
        }

        await Task.CompletedTask;
    }

    private void CaptureButton_Click(object? sender, EventArgs e)
    {
        StartDbWinCapture();
    }

    private void StartDbWinCapture()
    {
        if (_captureRunning)
        {
            AppendLog("[system] DBWIN capture is already running.");
            return;
        }

        try
        {
            _dbwin = new DBWinCapture(
                message => AppendLog("[dbg] " + message),
                message => AppendLog("[system] " + message));

            _dbwin.Start(_cts?.Token ?? CancellationToken.None);
            _captureRunning = true;
            _captureButton.Enabled = false;

            AppendLog("[system] DBWIN capture started.");
        }
        catch (Exception ex)
        {
            AppendLog("[system] Failed to start DBWIN capture: " + ex.Message);
        }
    }

    private static string ResolveExecutablePath(string input)
    {
        string text = (input ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Please enter an executable path or name.");

        if (Path.IsPathRooted(text))
        {
            if (File.Exists(text))
                return Path.GetFullPath(text);

            throw new FileNotFoundException("Executable not found.", text);
        }

        string local = Path.Combine(AppContext.BaseDirectory, text);
        if (File.Exists(local))
            return Path.GetFullPath(local);

        if (File.Exists(text))
            return Path.GetFullPath(text);

        if (!text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string exe = text + ".exe";
            string localExe = Path.Combine(AppContext.BaseDirectory, exe);
            if (File.Exists(localExe))
                return Path.GetFullPath(localExe);

            if (File.Exists(exe))
                return Path.GetFullPath(exe);
        }

        throw new FileNotFoundException(
            $"Could not find '{text}'. Try a full path, or place the executable next to this app.");
    }

    private void AppendLog(string message)
    {
        if (IsDisposed || Disposing)
            return;

        void Append()
        {
            if (IsDisposed || Disposing)
                return;

            _logBox.AppendText($"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        try
        {
            if (InvokeRequired)
                BeginInvoke((Action)Append);
            else
                Append();
        }
        catch
        {
        }
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        _closingOrExiting = true;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _dbwin?.Dispose();
        }
        catch
        {
        }

        _dbwin = null;
        _captureRunning = false;

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }

        try
        {
            _process?.Dispose();
        }
        catch
        {
        }

        _process = null;

        try
        {
            _cts?.Dispose();
        }
        catch
        {
        }

        _cts = null;
    }

    private void CleanupAfterFailure()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _dbwin?.Dispose();
        }
        catch
        {
        }

        _dbwin = null;
        _captureRunning = false;
        _captureButton.Enabled = true;

        try
        {
            _process?.Dispose();
        }
        catch
        {
        }

        _process = null;

        try
        {
            _cts?.Dispose();
        }
        catch
        {
        }

        _cts = null;

        _startButton.Enabled = true;
        _browseButton.Enabled = true;
        _pathBox.Enabled = true;
    }

    private sealed class DBWinCapture : IDisposable
    {
        private const string MutexName = "DBWinMutex";
        private const string BufferReadyEventName = "DBWIN_BUFFER_READY";
        private const string DataReadyEventName = "DBWIN_DATA_READY";
        private const string MappingName = "DBWIN_BUFFER";
        private const int BufferSize = 4096;

        private readonly Action<string> _onMessage;
        private readonly Action<string> _onStatus;
        private readonly Mutex _mutex;
        private readonly EventWaitHandle _bufferReady;
        private readonly EventWaitHandle _dataReady;
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;

        private CancellationToken _token;
        private Thread? _thread;
        private bool _disposed;

        public DBWinCapture(Action<string> onMessage, Action<string> onStatus)
        {
            _onMessage = onMessage;
            _onStatus = onStatus;

            bool createdNew;
            _mutex = new Mutex(false, MutexName, out createdNew);

            _bufferReady = new EventWaitHandle(false, EventResetMode.AutoReset, BufferReadyEventName);
            _dataReady = new EventWaitHandle(false, EventResetMode.AutoReset, DataReadyEventName);

            _mmf = MemoryMappedFile.CreateOrOpen(MappingName, BufferSize, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, BufferSize, MemoryMappedFileAccess.ReadWrite);
        }

        public void Start(CancellationToken token)
        {
            _token = token;
            _thread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "DBWIN Capture Thread"
            };
            _thread.Start();
        }

        private void ReadLoop()
        {
            try
            {
                _bufferReady.Set();

                while (!_token.IsCancellationRequested)
                {
                    if (!_dataReady.WaitOne(1000))
                        continue;

                    if (_token.IsCancellationRequested)
                        break;

                    uint pid = _view.ReadUInt32(0);
                    byte[] raw = new byte[BufferSize - 4];
                    _view.ReadArray(4, raw, 0, raw.Length);

                    int len = Array.IndexOf(raw, (byte)0);
                    if (len < 0) len = raw.Length;

                    string message = TryDecode(raw, len);

                    if (!string.IsNullOrWhiteSpace(message))
                        _onMessage($"[{pid}] {message.TrimEnd('\r', '\n')}");

                    _bufferReady.Set();
                }
            }
            catch (Exception ex)
            {
                _onStatus("DBWIN capture stopped: " + ex.Message);
            }
        }

        private static string TryDecode(byte[] data, int length)
        {
            if (length <= 0)
                return string.Empty;

            try
            {
                if (length >= 2 && data[1] == 0)
                    return Encoding.Unicode.GetString(data, 0, length);
                return Encoding.Default.GetString(data, 0, length);
            }
            catch
            {
                return Encoding.Default.GetString(data, 0, length);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            try
            {
                if (!_token.IsCancellationRequested)
                {
                    // no-op; cancellation source is owned by the form
                }
            }
            catch
            {
            }

            try
            {
                _bufferReady.Set();
            }
            catch
            {
            }

            try
            {
                _dataReady.Set();
            }
            catch
            {
            }

            try
            {
                _view.Dispose();
            }
            catch
            {
            }

            try
            {
                _mmf.Dispose();
            }
            catch
            {
            }

            try
            {
                _bufferReady.Dispose();
            }
            catch
            {
            }

            try
            {
                _dataReady.Dispose();
            }
            catch
            {
            }

            try
            {
                _mutex.Dispose();
            }
            catch
            {
            }
        }
    }
}