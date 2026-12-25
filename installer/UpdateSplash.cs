using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace WindowsTVSplash
{
    internal static class Program
    {
        private const string CloseEventName = @"Local\WindowsTV_UpdateSplashClose";

        [STAThread]
        private static void Main(string[] args)
        {
            string versionLabel = (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
                ? args[0].Trim()
                : "";

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SplashForm(versionLabel));
        }

        private sealed class SplashForm : Form
        {
            private readonly System.Windows.Forms.Timer _animTimer;
            private readonly System.Windows.Forms.Timer _watchdogTimer;
            private readonly Label _lblDots;
            private int _dotStep = 0;
            private EventWaitHandle _closeEvent;
            private Thread _waitThread;

            public SplashForm(string versionLabel)
            {
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
                StartPosition = FormStartPosition.Manual;
                Bounds = Screen.PrimaryScreen.Bounds;
                TopMost = true;
                ShowInTaskbar = false;
                BackColor = Color.FromArgb(10, 12, 18);
                Cursor = Cursors.No;
                DoubleBuffered = true;

                var title = new Label
                {
                    Text = string.IsNullOrEmpty(versionLabel)
                        ? "Updating WindowsTV"
                        : "Updating WindowsTV to " + versionLabel,
                    Font = new Font("Segoe UI Semibold", 26f, FontStyle.Bold),
                    ForeColor = Color.White,
                    AutoSize = true
                };

                var subtitle = new Label
                {
                    Text = "Installing update — please wait a moment",
                    Font = new Font("Segoe UI", 13f, FontStyle.Regular),
                    ForeColor = Color.FromArgb(190, 200, 218),
                    AutoSize = true
                };

                _lblDots = new Label
                {
                    Text = "●  ○  ○",
                    Font = new Font("Segoe UI", 14f, FontStyle.Regular),
                    ForeColor = Color.FromArgb(125, 211, 252),
                    AutoSize = true
                };

                Controls.Add(title);
                Controls.Add(subtitle);
                Controls.Add(_lblDots);

                Layout += (s, e) =>
                {
                    int cx = ClientSize.Width / 2;
                    int cy = ClientSize.Height / 2;
                    title.Location = new Point(cx - title.Width / 2, cy - 48);
                    subtitle.Location = new Point(cx - subtitle.Width / 2, cy + 8);
                    _lblDots.Location = new Point(cx - _lblDots.Width / 2, cy + 48);
                };

                _animTimer = new System.Windows.Forms.Timer { Interval = 380 };
                _animTimer.Tick += (s, e) =>
                {
                    _dotStep = (_dotStep + 1) % 3;
                    if (_dotStep == 0) _lblDots.Text = "●  ○  ○";
                    else if (_dotStep == 1) _lblDots.Text = "○  ●  ○";
                    else _lblDots.Text = "○  ○  ●";
                };
                _animTimer.Start();

                // Safety net: never stay stuck forever if the updated app fails to signal
                _watchdogTimer = new System.Windows.Forms.Timer { Interval = 30000 };
                _watchdogTimer.Tick += (s, e) => Close();
                _watchdogTimer.Start();

                try
                {
                    _closeEvent = new EventWaitHandle(false, EventResetMode.ManualReset, CloseEventName);
                    _waitThread = new Thread(() =>
                    {
                        try
                        {
                            _closeEvent.WaitOne(30000);
                            if (!IsDisposed && IsHandleCreated)
                                BeginInvoke((Action)Close);
                        }
                        catch { }
                    })
                    { IsBackground = true };
                    _waitThread.Start();
                }
                catch { }
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
                try { _watchdogTimer.Stop(); _watchdogTimer.Dispose(); } catch { }
                try { if (_closeEvent != null) { _closeEvent.Set(); _closeEvent.Dispose(); } } catch { }
                base.OnFormClosed(e);
            }
        }
    }
}
