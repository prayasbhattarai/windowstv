using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindowsTVSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupWizardForm());
        }
    }

    internal sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _start;
        private readonly long _length;
        private long _position;

        public BoundedReadStream(Stream inner, long start, long length)
        {
            _inner = inner;
            _start = start;
            _length = length;
            _inner.Seek(start, SeekOrigin.Begin);
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return _length; } }

        public override long Position
        {
            get { return _position; }
            set { Seek(value, SeekOrigin.Begin); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long remaining = _length - _position;
            if (remaining <= 0) return 0;
            if (count > remaining) count = (int)remaining;
            _inner.Seek(_start + _position, SeekOrigin.Begin);
            int read = _inner.Read(buffer, offset, count);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = _position;
            if (origin == SeekOrigin.Begin) target = offset;
            else if (origin == SeekOrigin.Current) target = _position + offset;
            else if (origin == SeekOrigin.End) target = _length + offset;
            if (target < 0) target = 0;
            if (target > _length) target = _length;
            _position = target;
            _inner.Seek(_start + _position, SeekOrigin.Begin);
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    internal sealed class SetupWizardForm : Form
    {
        private const string WinlogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        private const string Magic = "PTVSETUP";

        private Panel _pageUac;
        private Panel _pageWelcome;
        private Panel _pageProgress;
        private Panel _pageFinish;

        private PictureBox _picUacReference;
        private Image _uacReferenceImage;
        private Button _btnOpenUac;
        private Button _btnUacNext;
        private Button _btnUacCancel;
        private bool _uacOpenedOnce = false;

        private TextBox _txtInstallDir;
        private Button _btnBrowse;
        private CheckBox _chkDesktopShortcut;
        private CheckBox _chkStartMenuShortcuts;
        private CheckBox _chkCleanSetup;
        private Button _btnInstall;
        private Button _btnCancel;

        private Label _lblProgressStatus;
        private Label _lblProgressDetail;
        private ProgressBar _progressBar;

        private RadioButton _radReplaceLater;
        private RadioButton _radReplaceNow;
        private CheckBox _chkLaunchAfter;
        private Button _btnFinish;

        private string _installedDir = "";

        public SetupWizardForm()
        {
            Text = "WindowsTV Setup";
            Size = new Size(600, 610);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 22, 28);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.5f);

            BuildUacPage();
            BuildWelcomePage();
            BuildProgressPage();
            BuildFinishPage();
            ShowPage(_pageUac);

            Shown += (s, e) =>
            {
                _uacOpenedOnce = true;
            };
            FormClosed += (s, e) =>
            {
                if (_picUacReference != null) _picUacReference.Image = null;
                if (_uacReferenceImage != null)
                {
                    _uacReferenceImage.Dispose();
                    _uacReferenceImage = null;
                }
            };
        }

        private void BuildUacPage()
        {
            _pageUac = new Panel { Dock = DockStyle.Fill };
            _pageUac.Controls.Add(CreateHeader(
                "Welcome to WindowsTV Setup",
                "Step 1 of Setup — Security & installation overview."));

            var lblInstruction = new Label
            {
                Text = "WindowsTV runs safely with standard Windows User Account Control (UAC) protection enabled. You do not need to lower or disable UAC. Standard elevation prompts will only appear if you choose to replace the Windows Shell or install missing runtimes.",
                Location = new Point(24, 96),
                Size = new Size(536, 72),
                ForeColor = Color.FromArgb(230, 234, 242),
                Font = new Font("Segoe UI", 9.5f)
            };

            var lblDetails = new Label
            {
                Text = "• Keep UAC at its default Windows level (\"Notify me only when apps try to make changes\").\r\n"
                     + "• Installing to %LocalAppData%\\WindowsTV keeps app data isolated to your user account.\r\n"
                     + "• You can switch between WindowsTV and Explorer anytime using ShellSwapper.exe.",
                Location = new Point(24, 184),
                Size = new Size(536, 96),
                ForeColor = Color.FromArgb(190, 200, 218),
                Font = new Font("Segoe UI", 9.5f)
            };

            _picUacReference = new PictureBox
            {
                Location = new Point(24, 290),
                Size = new Size(536, 10),
                Visible = false
            };

            _btnOpenUac = new Button
            {
                Text = "Open UAC Settings",
                Location = new Point(24, 518),
                Size = new Size(156, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 52, 66),
                ForeColor = Color.White
            };
            _btnOpenUac.FlatAppearance.BorderColor = Color.FromArgb(74, 82, 102);
            _btnOpenUac.Click += (s, e) => OpenUacSettings(true);

            _btnUacNext = new Button
            {
                Text = "Continue",
                Location = new Point(370, 518),
                Size = new Size(96, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(16, 124, 16),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold)
            };
            _btnUacNext.FlatAppearance.BorderSize = 0;
            _btnUacNext.Click += (s, e) => ShowPage(_pageWelcome);

            _btnUacCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(474, 518),
                Size = new Size(86, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 52, 66),
                ForeColor = Color.White
            };
            _btnUacCancel.FlatAppearance.BorderColor = Color.FromArgb(74, 82, 102);
            _btnUacCancel.Click += (s, e) => Close();

            _pageUac.Controls.AddRange(new Control[]
            {
                lblInstruction, lblDetails, _picUacReference, _btnOpenUac, _btnUacNext, _btnUacCancel
            });
            Controls.Add(_pageUac);
        }

        private void OpenUacSettings(bool showError)
        {
            try
            {
                string uacExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "UserAccountControlSettings.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = File.Exists(uacExe) ? uacExe : "UserAccountControlSettings.exe",
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                if (showError)
                {
                    MessageBox.Show(
                        this,
                        "Could not open User Account Control Settings:\n\n" + ex.Message,
                        "WindowsTV Setup",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }

        private Panel CreateHeader(string title, string subtitle)
        {
            var header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 76,
                BackColor = Color.FromArgb(28, 31, 40),
                Padding = new Padding(24, 14, 24, 10)
            };
            var lblTitle = new Label
            {
                Text = title,
                Font = new Font("Segoe UI Semibold", 15f, FontStyle.Bold),
                ForeColor = Color.White,
                AutoSize = true,
                Location = new Point(24, 12)
            };
            var lblSub = new Label
            {
                Text = subtitle,
                Font = new Font("Segoe UI", 9.5f),
                ForeColor = Color.FromArgb(180, 188, 204),
                AutoSize = true,
                Location = new Point(25, 42)
            };
            header.Controls.Add(lblTitle);
            header.Controls.Add(lblSub);
            return header;
        }

        private void BuildWelcomePage()
        {
            _pageWelcome = new Panel { Dock = DockStyle.Fill };
            _pageWelcome.Controls.Add(CreateHeader("Welcome to WindowsTV Setup", "Choose where to install WindowsTV Launcher & Tools."));

            var lblDir = new Label
            {
                Text = "Destination Folder:",
                Location = new Point(26, 98),
                AutoSize = true,
                ForeColor = Color.FromArgb(220, 225, 235)
            };

            string defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WindowsTV");

            _txtInstallDir = new TextBox
            {
                Text = defaultDir,
                Location = new Point(26, 122),
                Size = new Size(432, 26),
                BackColor = Color.FromArgb(34, 38, 48),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            _btnBrowse = new Button
            {
                Text = "Browse...",
                Location = new Point(468, 121),
                Size = new Size(88, 28),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 52, 66),
                ForeColor = Color.White
            };
            _btnBrowse.FlatAppearance.BorderColor = Color.FromArgb(74, 82, 102);
            _btnBrowse.Click += (s, e) =>
            {
                using (var fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = _txtInstallDir.Text;
                    fbd.Description = "Select WindowsTV installation folder";
                    if (fbd.ShowDialog(this) == DialogResult.OK)
                    {
                        string chosen = fbd.SelectedPath;
                        if (!chosen.EndsWith("WindowsTV", StringComparison.OrdinalIgnoreCase))
                        {
                            chosen = Path.Combine(chosen, "WindowsTV");
                        }
                        _txtInstallDir.Text = chosen;
                    }
                }
            };

            _chkDesktopShortcut = new CheckBox
            {
                Text = "Create Desktop shortcut",
                Checked = true,
                AutoSize = true,
                Location = new Point(26, 170),
                ForeColor = Color.FromArgb(220, 225, 235)
            };
            _chkStartMenuShortcuts = new CheckBox
            {
                Text = "Create Start Menu shortcuts (WindowsTV, Shell Swapper, Setup PC)",
                Checked = true,
                AutoSize = true,
                Location = new Point(26, 198),
                ForeColor = Color.FromArgb(220, 225, 235)
            };
            _chkCleanSetup = new CheckBox
            {
                Text = "Initialize clean PC settings (reset cached layout & local data)",
                Checked = true,
                AutoSize = true,
                Location = new Point(26, 226),
                ForeColor = Color.FromArgb(220, 225, 235)
            };

            _btnInstall = new Button
            {
                Text = "Install",
                Location = new Point(374, 518),
                Size = new Size(92, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(16, 124, 16),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold)
            };
            _btnInstall.FlatAppearance.BorderSize = 0;
            _btnInstall.Click += async (s, e) => await StartInstallAsync();

            _btnCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(474, 518),
                Size = new Size(86, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(46, 52, 66),
                ForeColor = Color.White
            };
            _btnCancel.FlatAppearance.BorderColor = Color.FromArgb(74, 82, 102);
            _btnCancel.Click += (s, e) => Close();

            _pageWelcome.Controls.AddRange(new Control[]
            {
                lblDir, _txtInstallDir, _btnBrowse,
                _chkDesktopShortcut, _chkStartMenuShortcuts, _chkCleanSetup,
                _btnInstall, _btnCancel
            });
            Controls.Add(_pageWelcome);
        }

        private void BuildProgressPage()
        {
            _pageProgress = new Panel { Dock = DockStyle.Fill, Visible = false };
            _pageProgress.Controls.Add(CreateHeader("Installing WindowsTV", "Please wait while files are extracted to your PC..."));

            _lblProgressStatus = new Label
            {
                Text = "Preparing extraction...",
                Location = new Point(26, 112),
                Size = new Size(500, 22),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold)
            };

            _progressBar = new ProgressBar
            {
                Location = new Point(26, 144),
                Size = new Size(530, 24),
                Minimum = 0,
                Maximum = 100
            };

            _lblProgressDetail = new Label
            {
                Text = "",
                Location = new Point(26, 178),
                Size = new Size(530, 40),
                ForeColor = Color.FromArgb(170, 178, 194)
            };

            _pageProgress.Controls.AddRange(new Control[] { _lblProgressStatus, _progressBar, _lblProgressDetail });
            Controls.Add(_pageProgress);
        }

        private void BuildFinishPage()
        {
            _pageFinish = new Panel { Dock = DockStyle.Fill, Visible = false };
            _pageFinish.Controls.Add(CreateHeader("Installation Complete", "WindowsTV has been installed. Choose your Windows Shell option:"));

            var lblQuestion = new Label
            {
                Text = "Do you want to replace the Windows Shell with WindowsTV now or later?",
                Location = new Point(26, 98),
                Size = new Size(500, 24),
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
                ForeColor = Color.White
            };

            _radReplaceLater = new RadioButton
            {
                Text = "Replace Later (keep standard Windows Desktop; use ShellSwapper anytime)",
                Checked = true,
                AutoSize = true,
                Location = new Point(28, 136),
                ForeColor = Color.FromArgb(225, 230, 240)
            };

            _radReplaceNow = new RadioButton
            {
                Text = "Replace Shell Now (boot directly into WindowsTV on next sign-in)",
                Checked = false,
                AutoSize = true,
                Location = new Point(28, 168),
                ForeColor = Color.FromArgb(225, 230, 240)
            };

            var lblNote = new Label
            {
                Text = "Tip: You can switch back to explorer.exe anytime using ShellSwapper.exe.",
                Location = new Point(46, 196),
                Size = new Size(470, 24),
                ForeColor = Color.FromArgb(155, 165, 182)
            };

            _chkLaunchAfter = new CheckBox
            {
                Text = "Launch WindowsTV now",
                Checked = true,
                AutoSize = true,
                Location = new Point(28, 244),
                ForeColor = Color.FromArgb(225, 230, 240)
            };

            _radReplaceNow.CheckedChanged += (s, e) =>
            {
                if (_radReplaceNow.Checked)
                {
                    _chkLaunchAfter.Checked = false;
                }
            };

            _btnFinish = new Button
            {
                Text = "Finish",
                Location = new Point(464, 518),
                Size = new Size(96, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(16, 124, 16),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold)
            };
            _btnFinish.FlatAppearance.BorderSize = 0;
            _btnFinish.Click += (s, e) => CompleteWizard();

            _pageFinish.Controls.AddRange(new Control[]
            {
                lblQuestion, _radReplaceLater, _radReplaceNow, lblNote, _chkLaunchAfter, _btnFinish
            });
            Controls.Add(_pageFinish);
        }

        private void ShowPage(Panel target)
        {
            _pageUac.Visible = (target == _pageUac);
            _pageWelcome.Visible = (target == _pageWelcome);
            _pageProgress.Visible = (target == _pageProgress);
            _pageFinish.Visible = (target == _pageFinish);
        }

        private async Task StartInstallAsync()
        {
            string targetDir = _txtInstallDir.Text.Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                MessageBox.Show(this, "Please select a valid installation folder.", "WindowsTV Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _installedDir = targetDir;
            bool createDesktop = _chkDesktopShortcut.Checked;
            bool createStartMenu = _chkStartMenuShortcuts.Checked;
            bool cleanSetup = _chkCleanSetup.Checked;

            ShowPage(_pageProgress);
            ControlBox = false;

            try
            {
                await Task.Run(() => ExtractAndConfigure(targetDir, createDesktop, createStartMenu, cleanSetup));
                ControlBox = true;
                ShowPage(_pageFinish);
            }
            catch (Exception ex)
            {
                ControlBox = true;
                MessageBox.Show(this, "Installation failed:\n\n" + ex.Message, "WindowsTV Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ShowPage(_pageWelcome);
            }
        }

        private void ExtractAndConfigure(string targetDir, bool createDesktop, bool createStartMenu, bool cleanSetup)
        {
            Directory.CreateDirectory(targetDir);
            GrantUserWriteAccess(targetDir);
            string exePath = Application.ExecutablePath;

            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length < 16) throw new InvalidDataException("Installer payload footer missing.");
                fs.Seek(-16, SeekOrigin.End);
                byte[] footer = new byte[16];
                fs.Read(footer, 0, 16);

                string magic = Encoding.ASCII.GetString(footer, 8, 8);
                if (magic != Magic) throw new InvalidDataException("Installer payload signature not found.");

                long payloadStart = BitConverter.ToInt64(footer, 0);
                long payloadLen = (fs.Length - 16) - payloadStart;
                if (payloadStart <= 0 || payloadLen <= 0) throw new InvalidDataException("Invalid installer payload bounds.");

                using (var bounded = new BoundedReadStream(fs, payloadStart, payloadLen))
                using (var archive = new ZipArchive(bounded, ZipArchiveMode.Read))
                {
                    int total = archive.Entries.Count;
                    int done = 0;

                    foreach (var entry in archive.Entries)
                    {
                        string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                        string destPath = Path.GetFullPath(Path.Combine(targetDir, rel));
                        string fullRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                        if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destPath);
                        }
                        else
                        {
                            string parent = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            entry.ExtractToFile(destPath, true);
                        }

                        done++;
                        int pct = total > 0 ? (int)((done * 100L) / total) : 100;
                        if (done % 5 == 0 || done == total)
                        {
                            BeginInvoke((Action)(() =>
                            {
                                _progressBar.Value = Math.Min(100, Math.Max(0, pct));
                                _lblProgressStatus.Text = string.Format("Extracting files... ({0}%)", pct);
                                _lblProgressDetail.Text = entry.FullName;
                            }));
                        }
                    }
                }
            }

            if (cleanSetup)
            {
                string setupPc = Path.Combine(targetDir, "setuppc.exe");
                if (File.Exists(setupPc))
                {
                    var psi = new ProcessStartInfo(setupPc, "/s")
                    {
                        WorkingDirectory = targetDir,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p != null) p.WaitForExit(10000);
                    }
                }
            }

            InstallPrerequisites(targetDir);

            string mainExe = Path.Combine(targetDir, "tvkkv4.1.exe");
            EnsureFirewallRule(mainExe);
            string swapperExe = Path.Combine(targetDir, "ShellSwapper.exe");
            string setupExe = Path.Combine(targetDir, "setuppc.exe");

            if (createDesktop && File.Exists(mainExe))
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                CreateShortcut(Path.Combine(desktop, "WindowsTV.lnk"), mainExe, targetDir, "WindowsTV Launcher");
            }

            if (createStartMenu)
            {
                string startDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                    "WindowsTV");
                Directory.CreateDirectory(startDir);
                if (File.Exists(mainExe))
                    CreateShortcut(Path.Combine(startDir, "WindowsTV.lnk"), mainExe, targetDir, "WindowsTV Launcher");
                if (File.Exists(swapperExe))
                    CreateShortcut(Path.Combine(startDir, "Shell Swapper.lnk"), swapperExe, targetDir, "Windows Shell Swapper");
                if (File.Exists(setupExe))
                    CreateShortcut(Path.Combine(startDir, "Setup PC (Reset).lnk"), setupExe, targetDir, "Reset WindowsTV Settings");
            }
        }

        private void UpdateProgressUI(string status, string detail)
        {
            try
            {
                BeginInvoke((Action)(() =>
                {
                    _lblProgressStatus.Text = status;
                    _lblProgressDetail.Text = detail;
                }));
            }
            catch { }
        }

        private static bool IsDotNetDesktop6OrHigherInstalled()
        {
            try
            {
                string sharedDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "dotnet", "shared", "Microsoft.WindowsDesktop.App");
                if (!Directory.Exists(sharedDir)) return false;
                foreach (string dir in Directory.GetDirectories(sharedDir))
                {
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name)) continue;
                    int dot = name.IndexOf('.');
                    string majorStr = dot > 0 ? name.Substring(0, dot) : name;
                    int major;
                    if (int.TryParse(majorStr, out major) && major >= 6 &&
                        File.Exists(Path.Combine(dir, "System.Windows.Forms.dll")))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool IsWebView2Installed()
        {
            const string clientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            string[] subKeys = new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + clientGuid,
                @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + clientGuid
            };
            foreach (string sub in subKeys)
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(sub))
                    {
                        object pv = k != null ? k.GetValue("pv") : null;
                        if (pv != null && !string.IsNullOrWhiteSpace(pv.ToString()) && pv.ToString() != "0.0.0.0")
                            return true;
                    }
                }
                catch { }
            }
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\EdgeUpdate\Clients\" + clientGuid))
                {
                    object pv = k != null ? k.GetValue("pv") : null;
                    if (pv != null && !string.IsNullOrWhiteSpace(pv.ToString()) && pv.ToString() != "0.0.0.0")
                        return true;
                }
            }
            catch { }
            return false;
        }

        private void InstallPrerequisites(string targetDir)
        {
            string prereqDir = Path.Combine(targetDir, "_prereqs");
            if (!Directory.Exists(prereqDir)) return;

            try
            {
                string dotnetInstaller = Path.Combine(prereqDir, "windowsdesktop-runtime-win-x64.exe");
                if (!IsDotNetDesktop6OrHigherInstalled() && File.Exists(dotnetInstaller))
                {
                    UpdateProgressUI("Installing .NET Desktop Runtime (offline)...", "This may take a moment...");
                    RunQuietProcess(dotnetInstaller, "/install /quiet /norestart", 300000);
                }

                string wv2Installer = Path.Combine(prereqDir, "MicrosoftEdgeWebView2RuntimeInstallerX64.exe");
                if (!IsWebView2Installed() && File.Exists(wv2Installer))
                {
                    UpdateProgressUI("Installing Microsoft Edge WebView2 Runtime (offline)...", "This may take a moment...");
                    RunQuietProcess(wv2Installer, "/silent /install", 300000);
                }
            }
            finally
            {
                try { Directory.Delete(prereqDir, true); } catch { }
            }
        }

        private void EnsureFirewallRule(string mainExe)
        {
            if (!File.Exists(mainExe)) return;
            UpdateProgressUI("Configuring Windows Firewall...", "Allowing local remote and hotspot connections...");
            RunQuietProcess("netsh", "advfirewall firewall delete rule name=\"Prayas TV\"", 15000);
            RunQuietProcess("netsh", "advfirewall firewall delete rule name=\"WindowsTV\"", 15000);
            RunQuietProcess("netsh", string.Format("advfirewall firewall add rule name=\"WindowsTV\" dir=in action=allow program=\"{0}\" enable=yes profile=any", mainExe), 15000);
        }

        private static void RunQuietProcess(string fileName, string arguments, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(fileName, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(timeoutMs);
                }
            }
            catch { }
        }

        private static void GrantUserWriteAccess(string targetDir)
        {
            try
            {
                // Avoid broadening ACLs to all local Users (*S-1-5-32-545), which enables
                // DLL hijacking / binary replacement on multi-user machines.
                string fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                    .TrimEnd(Path.DirectorySeparatorChar);
                if (fullTarget.StartsWith(localAppData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return; // Already scoped to the installing user's profile
                }

                string userSid = WindowsIdentity.GetCurrent().User != null
                    ? WindowsIdentity.GetCurrent().User.Value
                    : null;
                if (string.IsNullOrEmpty(userSid)) return;

                var psi = new ProcessStartInfo("icacls", string.Format("\"{0}\" /grant *{1}:(OI)(CI)M /C /Q", fullTarget, userSid))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(15000);
                }
            }
            catch { }
        }

        private static void CreateShortcut(string lnkPath, string targetExe, string workDir, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            catch { }
        }

        private void CompleteWizard()
        {
            string mainExe = Path.Combine(_installedDir, "tvkkv4.1.exe");

            if (_radReplaceNow.Checked)
            {
                string shellValue = "\"" + mainExe + "\"";
                var confirm = MessageBox.Show(
                    this,
                    "Are you sure you want to replace the Windows Shell with:\n" + shellValue + "\n\nThis will launch WindowsTV instead of the standard Windows Desktop on next login.",
                    "Confirm Shell Replacement",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (confirm != DialogResult.Yes) return;

                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(WinlogonKey, true) ?? Registry.LocalMachine.CreateSubKey(WinlogonKey))
                    {
                        key.SetValue("Shell", shellValue);
                    }
                    MessageBox.Show(
                        this,
                        "Windows Shell updated to WindowsTV!\nIt will take effect after you sign out or restart.",
                        "Shell Replaced",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        this,
                        "Could not update Windows Shell:\n" + ex.Message,
                        "Registry Error",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return;
                }
            }

            if (_chkLaunchAfter.Checked && File.Exists(mainExe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(mainExe)
                    {
                        WorkingDirectory = _installedDir,
                        UseShellExecute = true
                    });
                }
                catch { }
            }

            Close();
        }
    }
}
