using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using SentinelRecorder.Data;

namespace SentinelRecorder;

public sealed class MainForm : Form
{
    private const string FfmpegDownloadUrl =
        "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    private const int MaxStderrLines = 40;
    private const int ErrorLinesToShow = 12;

    private readonly ComboBox fpsBox = new();
    private readonly TextBox ffmpegBox = new();
    private readonly TextBox outputBox = new();
    private readonly Button browseFfmpegButton = new();
    private readonly Button browseOutputButton = new();
    private readonly Button startButton = new();
    private readonly Button stopButton = new();
    private readonly Label statusLabel = new();
    private readonly Label timerLabel = new();
    private readonly ProgressBar downloadProgress = new();
    private readonly System.Windows.Forms.Timer uiTimer = new();

    private readonly IRecordingDao recordingDao = new SqliteRecordingDao(SqliteRecordingDao.DefaultDatabasePath());
    private readonly Queue<string> stderrTail = new();
    private readonly object stderrLock = new();

    private Process? recorder;
    private long currentRecordingId;
    private DateTime startedAt;
    private bool initializing;
    private bool databaseReady;
    private bool databaseWarningShown;
    private bool stopRequested;
    private bool allowClose;

    public MainForm()
    {
        Text = "Sentinel Recorder";
        MinimumSize = new Size(640, 430);
        Size = new Size(760, 500);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(23, 27, 35);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);

        var title = new Label {
            Text = "SENTINEL RECORDER",
            Font = new Font("Segoe UI", 21, FontStyle.Bold),
            ForeColor = Color.FromArgb(92, 180, 255),
            AutoSize = true,
            Location = new Point(28, 22)
        };
        Controls.Add(title);

        AddLabel("FFmpeg executable", 32, 92);
        ffmpegBox.SetBounds(32, 120, 550, 32);
        ffmpegBox.Text = GetBundledFfmpegPath();
        StyleTextBox(ffmpegBox);
        Controls.Add(ffmpegBox);

        browseFfmpegButton.Text = "Browse";
        browseFfmpegButton.SetBounds(592, 120, 115, 32);
        StyleButton(browseFfmpegButton);
        browseFfmpegButton.Click += (_, _) => BrowseFile(ffmpegBox, "FFmpeg executable|ffmpeg.exe|All files|*.*");
        Controls.Add(browseFfmpegButton);

        AddLabel("Save recording to", 32, 172);
        outputBox.SetBounds(32, 200, 550, 32);
        outputBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ScreenRecording.mp4");
        StyleTextBox(outputBox);
        Controls.Add(outputBox);

        browseOutputButton.Text = "Browse";
        browseOutputButton.SetBounds(592, 200, 115, 32);
        StyleButton(browseOutputButton);
        browseOutputButton.Click += (_, _) => BrowseSave();
        Controls.Add(browseOutputButton);

        AddLabel("Frame rate", 32, 252);
        fpsBox.SetBounds(32, 280, 150, 32);
        fpsBox.DropDownStyle = ComboBoxStyle.DropDownList;
        fpsBox.Items.AddRange(new object[] { "30 FPS", "60 FPS" });
        fpsBox.SelectedIndex = 0;
        fpsBox.BackColor = Color.FromArgb(38, 44, 55);
        fpsBox.ForeColor = Color.White;
        fpsBox.FlatStyle = FlatStyle.Flat;
        Controls.Add(fpsBox);

        statusLabel.Text = "Checking FFmpeg…";
        statusLabel.ForeColor = Color.LightGray;
        statusLabel.AutoSize = true;
        statusLabel.Location = new Point(210, 285);
        Controls.Add(statusLabel);

        downloadProgress.SetBounds(32, 325, 675, 14);
        downloadProgress.Visible = false;
        Controls.Add(downloadProgress);

        timerLabel.Text = "00:00:00";
        timerLabel.Font = new Font("Consolas", 22, FontStyle.Bold);
        timerLabel.ForeColor = Color.White;
        timerLabel.AutoSize = true;
        timerLabel.Location = new Point(32, 365);
        Controls.Add(timerLabel);

        startButton.Text = "START RECORDING";
        startButton.SetBounds(385, 360, 155, 42);
        StyleButton(startButton, Color.FromArgb(24, 135, 85));
        startButton.Enabled = false;
        startButton.Click += StartRecording;
        Controls.Add(startButton);

        stopButton.Text = "STOP";
        stopButton.SetBounds(552, 360, 155, 42);
        StyleButton(stopButton, Color.FromArgb(170, 55, 55));
        stopButton.Enabled = false;
        stopButton.Click += async (_, _) => await StopRecordingAsync();
        Controls.Add(stopButton);

        uiTimer.Interval = 500;
        uiTimer.Tick += (_, _) => {
            if (recorder is { HasExited: false })
                timerLabel.Text = (DateTime.Now - startedAt).ToString(@"hh\:mm\:ss");
        };

        Shown += async (_, _) => {
            await InitializeDatabaseAsync();
            await EnsureFfmpegAvailableAsync();
        };

        FormClosing += async (_, e) => {
            if (allowClose || recorder is not { HasExited: false }) return;
            e.Cancel = true;
            await StopRecordingAsync();
            allowClose = true;
            Close();
        };

        FormClosed += (_, _) => uiTimer.Dispose();
    }

    private static string GetBundledFfmpegPath() =>
        Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");

    // ---------- Database ----------

    private async Task InitializeDatabaseAsync()
    {
        try
        {
            await recordingDao.InitializeAsync();
            databaseReady = true;
        }
        catch (Exception ex)
        {
            databaseReady = false;
            ReportDatabaseError("open the history database", ex);
        }
    }

    private async Task<long> TryInsertRecordingAsync(string output, int fps)
    {
        if (!databaseReady) return 0;
        try
        {
            return await recordingDao.InsertAsync(output, fps, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            ReportDatabaseError("save this recording to history", ex);
            return 0;
        }
    }

    private async Task TryCompleteRecordingAsync(long id, string status)
    {
        if (!databaseReady || id == 0) return;
        try
        {
            await recordingDao.CompleteAsync(id, DateTime.UtcNow, status);
        }
        catch (Exception ex)
        {
            ReportDatabaseError("update recording history", ex);
        }
    }

    // A history failure must never stop or hide a recording, so it is logged and shown once.
    private void ReportDatabaseError(string action, Exception ex)
    {
        Debug.WriteLine(ex);
        if (databaseWarningShown) return;
        databaseWarningShown = true;
        MessageBox.Show(this,
            $"Could not {action}. The recording itself is not affected.\n\n{ex.Message}",
            "History warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // ---------- FFmpeg setup ----------

    private async Task EnsureFfmpegAvailableAsync()
    {
        if (initializing) return;
        initializing = true;
        SetDownloadUi(true, "Checking for FFmpeg…");

        string destination = GetBundledFfmpegPath();
        try
        {
            if (!File.Exists(destination))
            {
                statusLabel.Text = "FFmpeg missing — downloading automatically…";
                await DownloadAndInstallFfmpegAsync(destination);
            }

            if (!File.Exists(destination))
                throw new FileNotFoundException("FFmpeg download finished, but ffmpeg.exe was not found.");

            ffmpegBox.Text = destination;
            statusLabel.Text = "FFmpeg ready";
            statusLabel.ForeColor = Color.LightGreen;
            startButton.Enabled = true;
        }
        catch (Exception ex)
        {
            statusLabel.Text = "FFmpeg setup failed";
            statusLabel.ForeColor = Color.OrangeRed;
            MessageBox.Show(this,
                "FFmpeg could not be downloaded automatically.\n\n" +
                ex.Message + "\n\nYou can manually select ffmpeg.exe using Browse.",
                "FFmpeg setup error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            startButton.Enabled = File.Exists(ffmpegBox.Text.Trim().Trim('"'));
        }
        finally
        {
            SetDownloadUi(false, statusLabel.Text);
            initializing = false;
        }
    }

    private async Task DownloadAndInstallFfmpegAsync(string destination)
    {
        string tempZip = Path.Combine(Path.GetTempPath(), "sentinel-ffmpeg-" + Guid.NewGuid().ToString("N") + ".zip");
        string tempExtract = Path.Combine(Path.GetTempPath(), "sentinel-ffmpeg-" + Guid.NewGuid().ToString("N"));

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using var response = await http.GetAsync(FfmpegDownloadUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            long? total = response.Content.Headers.ContentLength;
            await using (var input = await response.Content.ReadAsStreamAsync())
            await using (var output = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    received += read;
                    if (total is > 0)
                    {
                        int percent = (int)Math.Clamp(received * 100L / total.Value, 0, 100);
                        downloadProgress.Value = percent;
                        statusLabel.Text = $"Downloading FFmpeg… {percent}%";
                    }
                    else
                    {
                        statusLabel.Text = $"Downloading FFmpeg… {received / (1024 * 1024)} MB";
                    }
                }
            }

            statusLabel.Text = "Extracting FFmpeg…";
            Directory.CreateDirectory(tempExtract);
            ZipFile.ExtractToDirectory(tempZip, tempExtract);

            string? found = Directory.GetFiles(tempExtract, "ffmpeg.exe", SearchOption.AllDirectories)
                                     .FirstOrDefault(p => string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "bin", StringComparison.OrdinalIgnoreCase));
            if (found is null)
                throw new FileNotFoundException("The downloaded FFmpeg archive did not contain bin\\ffmpeg.exe.");

            File.Copy(found, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, recursive: true); } catch { }
        }
    }

    private void SetDownloadUi(bool downloading, string message)
    {
        browseFfmpegButton.Enabled = !downloading;
        browseOutputButton.Enabled = !downloading;
        fpsBox.Enabled = !downloading;
        startButton.Enabled = !downloading && File.Exists(ffmpegBox.Text.Trim().Trim('"'));
        downloadProgress.Visible = downloading;
        if (downloading) downloadProgress.Value = 0;
        statusLabel.Text = message;
    }

    // ---------- Browse dialogs ----------

    private void BrowseFile(TextBox target, string filter)
    {
        using var dialog = new OpenFileDialog { Filter = filter };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        target.Text = dialog.FileName;
        if (File.Exists(dialog.FileName))
        {
            statusLabel.Text = "FFmpeg ready";
            statusLabel.ForeColor = Color.LightGreen;
            startButton.Enabled = recorder is null;
        }
    }

    private void BrowseSave()
    {
        using var dialog = new SaveFileDialog {
            Filter = "MP4 video|*.mp4",
            DefaultExt = "mp4",
            FileName = Path.GetFileName(outputBox.Text)
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            outputBox.Text = dialog.FileName;
    }

    // ---------- Recording ----------

    private async void StartRecording(object? sender, EventArgs e)
    {
        if (recorder is { HasExited: false }) return;

        string ffmpeg = ffmpegBox.Text.Trim().Trim('"');
        string output = outputBox.Text.Trim().Trim('"');

        if (!File.Exists(ffmpeg))
        {
            startButton.Enabled = false;
            await EnsureFfmpegAvailableAsync();
            return;
        }
        if (string.IsNullOrWhiteSpace(output) || !output.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Please choose a valid .mp4 output path.",
                "Invalid output", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Disable inputs immediately so a second click or a mid-recording edit cannot race this start.
        startButton.Enabled = false;
        browseFfmpegButton.Enabled = false;
        browseOutputButton.Enabled = false;
        fpsBox.Enabled = false;

        try
        {
            string? folder = Path.GetDirectoryName(output);
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            ResetControls();
            MessageBox.Show(this, "Could not create the output folder.\n\n" + ex.Message,
                "Could not start recording", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        int fps = fpsBox.SelectedIndex == 1 ? 60 : 30;
        ClearStderrTail();
        stopRequested = false;

        var process = new Process {
            StartInfo = new ProcessStartInfo {
                FileName = ffmpeg,
                Arguments = $"-hide_banner -y -f gdigrab -framerate {fps} -i desktop -c:v libx264 -preset ultrafast -pix_fmt yuv420p -movflags +faststart \"{output}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true
            },
            // Must be set before Start() so an instant crash is still reported.
            EnableRaisingEvents = true
        };
        process.Exited += OnRecorderExited;
        process.ErrorDataReceived += (_, args) => AddStderrLine(args.Data);

        currentRecordingId = await TryInsertRecordingAsync(output, fps);

        // Assign before Start() so an Exited event that fires immediately still matches.
        recorder = process;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("FFmpeg process could not be started.");
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            recorder = null;
            process.Dispose();
            long failedId = currentRecordingId;
            currentRecordingId = 0;
            await TryCompleteRecordingAsync(failedId, RecordingStatus.Failed);
            ResetControls();
            MessageBox.Show(this, ex.Message, "Could not start recording",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        startedAt = DateTime.Now;
        timerLabel.Text = "00:00:00";
        statusLabel.Text = "Recording…";
        statusLabel.ForeColor = Color.LightGreen;
        stopButton.Enabled = true;
        uiTimer.Start();
    }

    // Exited fires on a thread-pool thread, so hand the work to the UI thread.
    private void OnRecorderExited(object? sender, EventArgs e)
    {
        if (sender is not Process process || IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(() => _ = HandleRecorderExitedAsync(process)));
    }

    private async Task HandleRecorderExitedAsync(Process process)
    {
        // Ignore the exit we caused ourselves in StopRecordingAsync, and any stale process.
        if (stopRequested || !ReferenceEquals(process, recorder)) return;

        int exitCode = TryGetExitCode(process);
        long id = currentRecordingId;
        string errors = GetStderrTail(ErrorLinesToShow);

        recorder = null;
        currentRecordingId = 0;
        uiTimer.Stop();
        process.Dispose();

        await TryCompleteRecordingAsync(id, RecordingStatus.Failed);

        statusLabel.Text = $"Recording stopped unexpectedly (exit code {exitCode})";
        statusLabel.ForeColor = Color.OrangeRed;
        ResetControls();

        MessageBox.Show(this,
            "FFmpeg stopped while recording.\n\n" +
            (errors.Length > 0 ? errors : "No error output was reported."),
            "Recording failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private async Task StopRecordingAsync()
    {
        var current = recorder;
        if (current is null) return;

        stopRequested = true;
        stopButton.Enabled = false;
        statusLabel.Text = "Finishing video…";
        uiTimer.Stop();

        string? problem = null;
        int exitCode = -1;

        try
        {
            if (!current.HasExited)
            {
                try
                {
                    // "q" asks FFmpeg to finalize the MP4 cleanly.
                    await current.StandardInput.WriteLineAsync("q");
                    await current.StandardInput.FlushAsync();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    // Input already closed because FFmpeg is exiting; the wait below covers it.
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    await current.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    problem = "FFmpeg did not finish within 15 seconds and was stopped. The video file may be incomplete.";
                    try { current.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { /* already exited */ }
                    await current.WaitForExitAsync();
                }
            }
            exitCode = TryGetExitCode(current);
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }

        long id = currentRecordingId;
        string finalStatus = exitCode == 0 && problem is null ? RecordingStatus.Completed : RecordingStatus.Failed;
        string errors = GetStderrTail(ErrorLinesToShow);

        recorder = null;
        currentRecordingId = 0;
        current.Dispose();

        await TryCompleteRecordingAsync(id, finalStatus);

        ResetControls();
        stopRequested = false;

        if (finalStatus == RecordingStatus.Completed)
        {
            statusLabel.Text = "Recording saved";
            statusLabel.ForeColor = Color.LightGreen;
        }
        else
        {
            statusLabel.Text = "Recording finished with errors";
            statusLabel.ForeColor = Color.OrangeRed;
            MessageBox.Show(this,
                (problem ?? $"FFmpeg exited with code {exitCode}.") +
                (errors.Length > 0 ? "\n\n" + errors : ""),
                "Recording finished with errors", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // Restores the controls to the idle state (no recording in progress).
    private void ResetControls()
    {
        startButton.Enabled = File.Exists(ffmpegBox.Text.Trim().Trim('"'));
        stopButton.Enabled = false;
        fpsBox.Enabled = true;
        browseFfmpegButton.Enabled = true;
        browseOutputButton.Enabled = true;
    }

    // ---------- FFmpeg stderr tail ----------

    private void AddStderrLine(string? line)
    {
        if (line is null) return;
        lock (stderrLock)
        {
            stderrTail.Enqueue(line);
            while (stderrTail.Count > MaxStderrLines)
                stderrTail.Dequeue();
        }
    }

    private void ClearStderrTail()
    {
        lock (stderrLock) stderrTail.Clear();
    }

    private string GetStderrTail(int lines)
    {
        lock (stderrLock)
            return string.Join(Environment.NewLine, stderrTail.TakeLast(lines));
    }

    private static int TryGetExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { return -1; }
    }

    // ---------- UI helpers ----------

    private void AddLabel(string text, int x, int y)
    {
        Controls.Add(new Label {
            Text = text, AutoSize = true,
            ForeColor = Color.FromArgb(205, 213, 225),
            Location = new Point(x, y)
        });
    }

    private static void StyleTextBox(TextBox box)
    {
        box.BackColor = Color.FromArgb(38, 44, 55);
        box.ForeColor = Color.White;
        box.BorderStyle = BorderStyle.FixedSingle;
    }

    private static void StyleButton(Button button, Color? color = null)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.BackColor = color ?? Color.FromArgb(54, 87, 125);
        button.ForeColor = Color.White;
        button.Cursor = Cursors.Hand;
    }
}
