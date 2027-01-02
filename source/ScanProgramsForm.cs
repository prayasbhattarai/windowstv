using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TVKKApp
{
    public class ProgramEntry
    {
        public string Name { get; set; }
        public string ExePath { get; set; }
        public string IconPath { get; set; }
    }

    public class ProgramsCache
    {
        public string ScanDate { get; set; }
        public string MachineName { get; set; }
        public string UserName { get; set; }
        public int Count { get; set; }
        public DateTime CachedAt { get; set; }
        public List<ProgramEntry> Programs { get; set; } = new List<ProgramEntry>();
    }

    public class SelectedProgramResult
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string Icon { get; set; }  // base64
    }

    public class ScanProgramsForm : Form
    {
        // --- Dark Title Bar (Windows 10/11) ---
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        // --- Shell Item Image Factory (UWP / Microsoft Store App Icons) ---
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
            public SIZE(int w, int h) { cx = w; cy = h; }
        }

        private static Bitmap ExtractShellItemBitmap(string shellPath, int size)
        {
            if (string.IsNullOrWhiteSpace(shellPath)) return null;
            IntPtr hBitmap = IntPtr.Zero;
            try
            {
                Guid iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                SHCreateItemFromParsingName(shellPath, IntPtr.Zero, ref iid, out IShellItemImageFactory factory);
                if (factory != null)
                {
                    // SIIGBF_BIGGERSIZEOK (0x1) | SIIGBF_ICONONLY (0x4)
                    int hr = factory.GetImage(new SIZE(size, size), 0x05, out hBitmap);
                    if (hr == 0 && hBitmap != IntPtr.Zero)
                    {
                        using (var bmp = Image.FromHbitmap(hBitmap))
                        {
                            return new Bitmap(bmp);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    try { DeleteObject(hBitmap); } catch { }
                }
            }
            return null;
        }

        // --- Theme Colors ---
        private static readonly Color BgDark = Color.FromArgb(30, 30, 30);
        private static readonly Color BgMedium = Color.FromArgb(40, 40, 40);
        private static readonly Color BgInput = Color.FromArgb(50, 50, 50);
        private static readonly Color TextWhite = Color.FromArgb(235, 235, 235);
        private static readonly Color TextGray = Color.FromArgb(155, 155, 155);
        private static readonly Color AccentBlue = Color.FromArgb(55, 130, 220);
        private static readonly Color AccentGreen = Color.FromArgb(40, 167, 69);
        private static readonly Color BorderDark = Color.FromArgb(65, 65, 65);

        // Pre-allocated GDI+ brushes — creating SolidBrush inline on every ListView repaint
        // causes a GDI object leak that can crash the process after ~10 000 repaints.
        private static readonly SolidBrush _listSelectedBrush = new SolidBrush(Color.FromArgb(60, 90, 140));
        private static readonly SolidBrush _listBgBrush       = new SolidBrush(BgMedium);

        // --- Controls ---
        private Label statusLabel;
        private CheckBox cacheCheckBox;
        private Panel searchPanel;
        private TextBox searchBox;
        private ListView programListView;
        private Button addButton;
        private Button cancelButton;
        private Button refreshButton;
        private Label hintLabel;
        private ImageList iconImageList;

        // --- Data ---
        private List<ProgramEntry> allPrograms = new List<ProgramEntry>();
        private string cacheFilePath;
        private bool loadedFromCache = false;

        // Icon key cache — avoids re-extracting icons from disk on every search filter keystroke.
        // Maps lower-cased file path → ImageList key string.
        private readonly Dictionary<string, string> _iconKeyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int _iconKeyIdx = 0;
        private CancellationTokenSource _loadCts;
        private System.Windows.Forms.Timer _searchDebounceTimer;
        private bool _isClosing = false;

        // --- Public Result ---
        public List<SelectedProgramResult> SelectedPrograms { get; private set; } = new List<SelectedProgramResult>();

        public ScanProgramsForm()
        {
            cacheFilePath = AppPaths.ProgramsCacheFile;
            BuildUI();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int value = 1;
                DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
            }
            catch { /* Pre-20H1 fallback: title bar stays default */ }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            this.BringToFront();
            this.Activate();
            FocusProgramListFirstItem();
            LoadPrograms(useCache: true);
        }

        // =====================================================================
        //  UI LAYOUT
        // =====================================================================
        private void BuildUI()
        {
            // --- Form Properties ---
            this.Text = "Scan Installed Programs";
            this.Size = new Size(500, 640);
            this.MinimumSize = new Size(420, 500);
            this.StartPosition = FormStartPosition.CenterParent;
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.BackColor = BgDark;
            this.ForeColor = TextWhite;
            this.Font = new Font("Segoe UI", 9.5f);
            this.ShowInTaskbar = false;
            this.KeyPreview = true;
            this.KeyDown += Form_KeyDown;

            int pad = 16;
            int cw = this.ClientSize.Width - pad * 2; // content width
            int y = 14;

            // --- Status Label ---
            statusLabel = new Label
            {
                Text = "Loading...",
                Location = new Point(pad, y),
                Size = new Size(cw - 44, 24),
                ForeColor = TextWhite,
                Font = new Font("Segoe UI", 10f, FontStyle.Regular)
            };
            this.Controls.Add(statusLabel);

            // --- Refresh Button ---
            refreshButton = new Button
            {
                Text = "↻",
                Size = new Size(34, 28),
                Location = new Point(this.ClientSize.Width - pad - 34, y - 2),
                FlatStyle = FlatStyle.Flat,
                BackColor = AccentBlue,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            refreshButton.FlatAppearance.BorderSize = 0;
            refreshButton.Click += (s, e) => LoadPrograms(useCache: false);
            this.Controls.Add(refreshButton);

            y += 32;

            // --- Cache Checkbox ---
            cacheCheckBox = new CheckBox
            {
                Text = "  Cache loaded (press 0 to update)",
                Location = new Point(pad + 16, y),
                Size = new Size(cw, 20),
                ForeColor = TextGray,
                Font = new Font("Segoe UI", 8.5f),
                Checked = true,
                FlatStyle = FlatStyle.Standard,
                BackColor = BgDark
            };
            this.Controls.Add(cacheCheckBox);

            y += 34;

            // --- Search Panel ---
            searchPanel = new Panel
            {
                Location = new Point(pad, y),
                Size = new Size(cw, 34),
                BackColor = BgInput,
                Cursor = Cursors.IBeam
            };
            searchPanel.Paint += (s, e) =>
            {
                bool focused = searchBox != null && searchBox.Focused;
                if (focused)
                {
                    using (var pen = new Pen(AccentBlue, 2f))
                        e.Graphics.DrawRectangle(pen, 1, 1, searchPanel.Width - 3, searchPanel.Height - 3);
                }
                else
                {
                    using (var pen = new Pen(BorderDark))
                        e.Graphics.DrawRectangle(pen, 0, 0, searchPanel.Width - 1, searchPanel.Height - 1);
                }
            };
            searchPanel.Click += (s, e) => FocusSearchBox();

            var searchIcon = new Label
            {
                Text = "🔍",
                Location = new Point(6, 4),
                Size = new Size(26, 26),
                ForeColor = TextGray,
                Font = new Font("Segoe UI", 10f),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.IBeam
            };
            searchIcon.Click += (s, e) => FocusSearchBox();
            searchPanel.Controls.Add(searchIcon);

            searchBox = new TextBox
            {
                Location = new Point(34, 6),
                Size = new Size(cw - 46, 22),
                BackColor = BgInput,
                ForeColor = TextWhite,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 10f),
                TabStop = true
            };
            searchBox.Enter += (s, e) => searchPanel.Invalidate();
            searchBox.Leave += (s, e) => searchPanel.Invalidate();
            // .NET 6 supports PlaceholderText but use SendMessage as fallback
            try { searchBox.PlaceholderText = "Filter by Name..."; } catch { }
            _searchDebounceTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _searchDebounceTimer.Tick += (s, ev) =>
            {
                _searchDebounceTimer.Stop();
                if (!_isClosing && !this.IsDisposed)
                    ApplySearchFilter();
            };
            searchBox.TextChanged += SearchBox_TextChanged;
            searchPanel.Controls.Add(searchBox);
            this.Controls.Add(searchPanel);

            y += 44;

            // --- Icon ImageList ---
            iconImageList = new ImageList
            {
                ImageSize = new Size(24, 24),
                ColorDepth = ColorDepth.Depth32Bit
            };

            // --- Program ListView ---
            int listHeight = this.ClientSize.Height - y - 90;
            programListView = new ListView
            {
                Location = new Point(pad, y),
                Size = new Size(cw, listHeight),
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                BackColor = BgMedium,
                ForeColor = TextWhite,
                BorderStyle = BorderStyle.FixedSingle,
                SmallImageList = iconImageList,
                HeaderStyle = ColumnHeaderStyle.None,
                Font = new Font("Segoe UI", 10f),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
            };
            programListView.Columns.Add("Name", cw - 28);
            // Owner-draw for better dark-theme selection highlight
            programListView.OwnerDraw = true;
            programListView.DrawColumnHeader += ListView_DrawColumnHeader;
            programListView.DrawItem += ListView_DrawItem;
            programListView.DrawSubItem += ListView_DrawSubItem;
            this.Controls.Add(programListView);

            y += listHeight + 8;

            // --- Hint Label ---
            hintLabel = new Label
            {
                Text = "Select which programs to add (Ctrl/Shift for multiple)",
                Location = new Point(pad, y),
                Size = new Size(cw, 18),
                ForeColor = TextGray,
                Font = new Font("Segoe UI", 8f),
                TextAlign = ContentAlignment.MiddleCenter,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            this.Controls.Add(hintLabel);

            y += 24;

            // --- Buttons ---
            int btnW = (cw - 20) / 2;

            addButton = new Button
            {
                Text = "Add selected",
                Size = new Size(btnW, 38),
                Location = new Point(pad, y),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgMedium,
                ForeColor = TextWhite,
                Font = new Font("Segoe UI Semibold", 10f),
                Cursor = Cursors.Hand,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left
            };
            addButton.FlatAppearance.BorderColor = BorderDark;
            addButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 60, 60);
            addButton.Click += AddButton_Click;
            this.Controls.Add(addButton);

            cancelButton = new Button
            {
                Text = "Cancel",
                Size = new Size(btnW, 38),
                Location = new Point(pad + btnW + 20, y),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgMedium,
                ForeColor = TextWhite,
                Font = new Font("Segoe UI Semibold", 10f),
                Cursor = Cursors.Hand,
                DialogResult = DialogResult.Cancel,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            cancelButton.FlatAppearance.BorderColor = BorderDark;
            cancelButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 60, 60);
            this.Controls.Add(cancelButton);

            this.AcceptButton = addButton;
            this.CancelButton = cancelButton;
        }

        // =====================================================================
        //  OWNER-DRAW LISTVIEW (dark theme selection)
        // =====================================================================
        private void ListView_DrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            e.DrawDefault = true;
        }

        private void ListView_DrawItem(object sender, DrawListViewItemEventArgs e)
        {
            // Background — use pre-allocated static brushes to avoid GDI leak on every repaint
            if (e.Item.Selected)
            {
                e.Graphics.FillRectangle(_listSelectedBrush, e.Bounds);
            }
            else
            {
                e.Graphics.FillRectangle(_listBgBrush, e.Bounds);
            }

            // Draw icon
            if (e.Item.ImageKey != null && iconImageList.Images.ContainsKey(e.Item.ImageKey))
            {
                var img = iconImageList.Images[e.Item.ImageKey];
                int iconY = e.Bounds.Y + (e.Bounds.Height - 24) / 2;
                e.Graphics.DrawImage(img, new Rectangle(e.Bounds.X + 4, iconY, 24, 24));
            }

            // Draw text
            var textBounds = new Rectangle(e.Bounds.X + 32, e.Bounds.Y, e.Bounds.Width - 36, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.Item.Text, programListView.Font, textBounds,
                e.Item.Selected ? Color.White : TextWhite,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // Focus rectangle
            if (e.Item.Focused)
            {
                using (var pen = new Pen(Color.FromArgb(100, 160, 230), 1))
                {
                    e.Graphics.DrawRectangle(pen, e.Bounds.X, e.Bounds.Y, e.Bounds.Width - 1, e.Bounds.Height - 1);
                }
            }
        }

        private void ListView_DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            // Handled by DrawItem
        }

        // =====================================================================
        //  KEYBOARD
        // =====================================================================
        private void FocusSearchBox()
        {
            if (searchBox == null || searchBox.IsDisposed) return;
            searchBox.Focus();
            searchBox.SelectionStart = searchBox.TextLength;
            searchPanel?.Invalidate();
        }

        private void FocusProgramListFirstItem()
        {
            if (programListView == null || programListView.IsDisposed) return;
            programListView.Focus();
            if (programListView.Items.Count > 0)
            {
                if (programListView.SelectedItems.Count == 0 && programListView.FocusedItem == null)
                {
                    programListView.Items[0].Selected = true;
                    programListView.Items[0].Focused = true;
                    programListView.EnsureVisible(0);
                }
                else if (programListView.FocusedItem == null)
                {
                    programListView.Items[0].Focused = true;
                    programListView.EnsureVisible(0);
                }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (searchBox != null && searchBox.Focused)
            {
                if (keyData == Keys.Down || keyData == Keys.Enter)
                {
                    if (_searchDebounceTimer != null && _searchDebounceTimer.Enabled)
                    {
                        _searchDebounceTimer.Stop();
                        ApplySearchFilter();
                    }
                    FocusProgramListFirstItem();
                    return true;
                }
                if (keyData == Keys.Escape)
                {
                    if (!string.IsNullOrEmpty(searchBox.Text))
                    {
                        searchBox.Clear();
                        return true;
                    }
                    FocusProgramListFirstItem();
                    return true;
                }
            }
            else if (programListView != null && programListView.Focused && keyData == Keys.Up)
            {
                if (programListView.Items.Count == 0 ||
                    (programListView.FocusedItem != null && programListView.FocusedItem.Index == 0))
                {
                    FocusSearchBox();
                    return true;
                }
            }

            if (keyData == (Keys.Control | Keys.F) || (keyData == Keys.OemQuestion && searchBox != null && !searchBox.Focused))
            {
                FocusSearchBox();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void Form_KeyDown(object sender, KeyEventArgs e)
        {
            if ((e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0) && !searchBox.Focused)
            {
                LoadPrograms(useCache: false);
                e.Handled = true;
            }
        }

        // =====================================================================
        //  PROGRAM LOADING
        // =====================================================================
        private async void LoadPrograms(bool useCache)
        {
            if (_isClosing || this.IsDisposed) return;

            try { _loadCts?.Cancel(); _loadCts?.Dispose(); } catch { }
            _loadCts = new CancellationTokenSource();
            var ct = _loadCts.Token;

            this.Cursor = Cursors.WaitCursor;
            allPrograms.Clear();
            iconImageList.Images.Clear();
            _iconKeyMap.Clear();
            _iconKeyIdx = 0;
            programListView.Items.Clear();
            loadedFromCache = false;

            statusLabel.Text = "Scanning installed programs...";
            if (refreshButton != null) refreshButton.Enabled = false;

            string cPath = cacheFilePath;
            try
            {
                (List<ProgramEntry> loadedList, bool fromCache) = await Task.Run(() =>
                {
                    var list = new List<ProgramEntry>();
                    bool fromC = false;

                    // --- Try Cache (only when it belongs to this machine and user) ---
                    if (useCache && File.Exists(cPath))
                    {
                        try
                        {
                            string json = File.ReadAllText(cPath);
                            var cache = JsonSerializer.Deserialize<ProgramsCache>(json);
                            bool sameContext = cache != null
                                && string.Equals(cache.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(cache.UserName, Environment.UserName, StringComparison.OrdinalIgnoreCase);

                            if (sameContext && cache.Programs != null && cache.Programs.Count > 0)
                            {
                                var valid = cache.Programs
                                    .Where(p => !string.IsNullOrWhiteSpace(p.ExePath) &&
                                        (p.ExePath.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) || File.Exists(p.ExePath)))
                                    .ToList();
                                if (valid.Count > 0)
                                {
                                    list = valid;
                                    fromC = true;
                                }
                            }
                        }
                        catch { /* ignore corrupt cache */ }
                    }

                    ct.ThrowIfCancellationRequested();

                    // --- Fresh Scan ---
                    if (!fromC)
                    {
                        list = ScanAllPrograms();
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var cache = new ProgramsCache
                            {
                                ScanDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                MachineName = Environment.MachineName,
                                UserName = Environment.UserName,
                                Count = list.Count,
                                Programs = list
                            };
                            string json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
                            File.WriteAllText(cPath, json);
                        }
                        catch { }
                    }
                    else
                    {
                        list = list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    }

                    return (list, fromC);
                }, ct);

                if (ct.IsCancellationRequested || _isClosing || this.IsDisposed || !this.IsHandleCreated)
                    return;

                allPrograms = loadedList;
                loadedFromCache = fromCache;

                PopulateListView(allPrograms);
                if (searchBox == null || !searchBox.Focused)
                {
                    FocusProgramListFirstItem();
                }

                string src = loadedFromCache ? " from cache" : "";
                statusLabel.Text = $"Loaded {allPrograms.Count} programs{src}";
                cacheCheckBox.Checked = loadedFromCache;
            }
            catch (OperationCanceledException)
            {
                // Dialog closed or refreshed mid-scan
            }
            catch (Exception ex)
            {
                if (!_isClosing && !this.IsDisposed && this.IsHandleCreated)
                {
                    statusLabel.Text = $"Scan failed: {ex.Message}";
                    MainForm.LogLaunch($"[ScanProgramsForm] LoadPrograms failed: {ex.Message}");
                }
            }
            finally
            {
                if (!_isClosing && !this.IsDisposed && this.IsHandleCreated)
                {
                    if (refreshButton != null) refreshButton.Enabled = true;
                    this.Cursor = Cursors.Default;
                }
            }
        }

        private List<ProgramEntry> ScanAllPrograms()
        {
            var list = new List<ProgramEntry>();
            ScanFromProjectPhase3(list);
            ScanFromRegistry(list);
            ScanFromStartMenu(list);
            ScanFromStoreApps(list);

            var deduped = list
                .Where(p => !string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.ExePath))
                .GroupBy(p => p.ExePath.ToLowerInvariant())
                .Select(g => g.First())
                .ToList();

            // Pinned items: VacuumTube #1, Playnite #2
            var vacuumTube = deduped.FirstOrDefault(p =>
                p.Name.Equals("VacuumTube", StringComparison.OrdinalIgnoreCase) ||
                p.ExePath.IndexOf("VacuumTube", StringComparison.OrdinalIgnoreCase) >= 0);

            var playnite = deduped.FirstOrDefault(p =>
                p.Name.Equals("Playnite", StringComparison.OrdinalIgnoreCase) ||
                p.ExePath.IndexOf("Playnite.FullscreenApp", StringComparison.OrdinalIgnoreCase) >= 0);

            var others = deduped
                .Where(p => p != vacuumTube && p != playnite)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new List<ProgramEntry>();
            if (vacuumTube != null) result.Add(vacuumTube);
            if (playnite != null) result.Add(playnite);
            result.AddRange(others);

            return result;
        }

        private static string FindAppExecutable(string[] relativeCandidates, string portableSearchSubDir, string searchPattern, string[] standardInstallSubPaths)
        {
            string baseDir = Application.StartupPath;
            foreach (string rel in relativeCandidates)
            {
                string full = Path.Combine(baseDir, rel);
                if (File.Exists(full)) return full;
            }
            if (!string.IsNullOrEmpty(portableSearchSubDir))
            {
                string subDir = Path.Combine(baseDir, portableSearchSubDir);
                if (Directory.Exists(subDir))
                {
                    try
                    {
                        var files = Directory.GetFiles(subDir, searchPattern, SearchOption.AllDirectories);
                        if (files.Length > 0) return files[0];
                    }
                    catch { }
                }
            }

            string[] systemRoots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            foreach (string root in systemRoots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (string sub in standardInstallSubPaths)
                {
                    string full = Path.Combine(root, sub);
                    if (File.Exists(full)) return full;
                }
            }
            return null;
        }

        private void ScanFromProjectPhase3(List<ProgramEntry> list)
        {
            try
            {
                string vacuumExe = FindAppExecutable(
                    new[] { @"youtubeTV]\adblockedyt\VacuumTube.exe", @"youtubeTV]\VacuumTube.exe" },
                    "youtubeTV]",
                    "*VacuumTube*.exe",
                    new[] { @"Programs\VacuumTube\VacuumTube.exe", @"VacuumTube\VacuumTube.exe" });

                if (!string.IsNullOrEmpty(vacuumExe) && File.Exists(vacuumExe))
                {
                    list.Add(new ProgramEntry
                    {
                        Name = "VacuumTube",
                        ExePath = vacuumExe,
                        IconPath = vacuumExe
                    });
                }

                string playniteExe = FindAppExecutable(
                    new[] { @"game mode\Playnite\Playnite.FullscreenApp.exe" },
                    @"game mode\Playnite",
                    "*Playnite.FullscreenApp*.exe",
                    new[] { @"Playnite\Playnite.FullscreenApp.exe" });

                if (!string.IsNullOrEmpty(playniteExe) && File.Exists(playniteExe))
                {
                    list.Add(new ProgramEntry
                    {
                        Name = "Playnite",
                        ExePath = playniteExe,
                        IconPath = playniteExe
                    });
                }
            }
            catch { }
        }

        // =====================================================================
        //  REGISTRY SCANNING
        // =====================================================================
        private void ScanFromRegistry(List<ProgramEntry> list)
        {
            string[] regPaths =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };

            RegistryKey[] roots = { Registry.LocalMachine, Registry.CurrentUser };

            foreach (var root in roots)
            {
                foreach (var regPath in regPaths)
                {
                    try
                    {
                        using (var key = root.OpenSubKey(regPath))
                        {
                            if (key == null) continue;
                            foreach (var subName in key.GetSubKeyNames())
                            {
                                try
                                {
                                    using (var sub = key.OpenSubKey(subName))
                                    {
                                        if (sub == null) continue;

                                        var name = sub.GetValue("DisplayName") as string;
                                        if (string.IsNullOrWhiteSpace(name)) continue;

                                        // Skip system components & updates
                                        try
                                        {
                                            var sysComp = sub.GetValue("SystemComponent");
                                            if (sysComp != null && Convert.ToInt32(sysComp) == 1) continue;
                                        }
                                        catch { }
                                        if (!string.IsNullOrEmpty(sub.GetValue("ParentKeyName") as string)) continue;

                                        string exePath = FindExeFromRegistry(sub);
                                        if (string.IsNullOrEmpty(exePath)) continue;

                                        string iconPath = ExtractIconPathFromRegistry(sub) ?? exePath;

                                        list.Add(new ProgramEntry
                                        {
                                            Name = name,
                                            ExePath = exePath,
                                            IconPath = iconPath
                                        });
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private string FindExeFromRegistry(RegistryKey sub)
        {
            // 1. Try DisplayIcon → often points to main .exe
            var displayIcon = sub.GetValue("DisplayIcon") as string;
            if (!string.IsNullOrEmpty(displayIcon))
            {
                string path = displayIcon.Split(',')[0].Trim('"').Trim();
                if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                    return path;
            }

            // 2. Try InstallLocation + find .exe
            var installLoc = sub.GetValue("InstallLocation") as string;
            if (!string.IsNullOrEmpty(installLoc) && Directory.Exists(installLoc))
            {
                try
                {
                    // Sort for determinism; prefer a file that isn't an uninstaller/updater/helper
                    var exes = Directory.GetFiles(installLoc, "*.exe", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    string mainExe = exes.FirstOrDefault(f =>
                    {
                        string fn = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                        return !fn.Contains("unins") && !fn.Contains("uninst")
                            && !fn.Contains("setup") && !fn.Contains("update")
                            && !fn.Contains("helper") && !fn.Contains("crash");
                    }) ?? exes.FirstOrDefault();
                    if (!string.IsNullOrEmpty(mainExe)) return mainExe;
                }
                catch { }
            }

            return null;
        }

        private string ExtractIconPathFromRegistry(RegistryKey sub)
        {
            var displayIcon = sub.GetValue("DisplayIcon") as string;
            if (!string.IsNullOrEmpty(displayIcon))
            {
                string path = displayIcon.Split(',')[0].Trim('"').Trim();
                if (File.Exists(path)) return path;
            }
            return null;
        }

        // =====================================================================
        //  START MENU SCANNING
        // =====================================================================
        private void ScanFromStartMenu(List<ProgramEntry> list)
        {
            var dirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };

            foreach (var dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    foreach (var lnk in Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories))
                    {
                        try
                        {
                            string target = ResolveLnk(lnk);
                            if (string.IsNullOrEmpty(target)) continue;
                            if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!File.Exists(target)) continue;

                            // Skip uninstallers / updaters / setup programs
                            string fn = Path.GetFileNameWithoutExtension(target).ToLowerInvariant();
                            if (fn.Contains("unins") || fn.Contains("uninst") || fn.Contains("setup")
                                || fn.Contains("update") || fn.Contains("helper")) continue;

                            list.Add(new ProgramEntry
                            {
                                Name = Path.GetFileNameWithoutExtension(lnk),
                                ExePath = target,
                                IconPath = target
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private string ResolveLnk(string lnkPath)
        {
            dynamic shell = null;
            dynamic sc    = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                shell = Activator.CreateInstance(t);
                sc    = shell.CreateShortcut(lnkPath);
                return sc.TargetPath;
            }
            catch { return null; }
            finally
            {
                // Always release COM references even if TargetPath access throws
                if (sc    != null) try { Marshal.ReleaseComObject(sc);    } catch { }
                if (shell != null) try { Marshal.ReleaseComObject(shell); } catch { }
            }
        }

        // =====================================================================
        //  MICROSOFT STORE / UWP / MSIX APPS SCANNING
        // =====================================================================
        private void ScanFromStoreApps(List<ProgramEntry> list)
        {
            try
            {
                string script = "Get-StartApps | Where-Object { $_.AppID -like '*!*' } | Select-Object Name, AppID | ConvertTo-Json -Compress";
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                string psPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(psPath)) psPath = "powershell.exe";

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = psPath,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8
                };

                string json = "";
                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    if (proc != null)
                    {
                        json = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(10000);
                    }
                }

                json = (json ?? "").Trim();
                if (string.IsNullOrEmpty(json)) return;

                using (var doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                            AddStoreAppElement(list, el);
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        AddStoreAppElement(list, doc.RootElement);
                    }
                }
            }
            catch { }
        }

        private static void AddStoreAppElement(List<ProgramEntry> list, JsonElement el)
        {
            string name = el.TryGetProperty("Name", out var nProp) ? nProp.GetString() : null;
            string appId = el.TryGetProperty("AppID", out var aProp) ? aProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(appId)) return;

            string shellPath = "shell:AppsFolder\\" + appId.Trim();
            list.Add(new ProgramEntry
            {
                Name = name.Trim(),
                ExePath = shellPath,
                IconPath = shellPath
            });
        }

        // =====================================================================
        //  LISTVIEW POPULATION
        // =====================================================================
        private void PopulateListView(List<ProgramEntry> programs)
        {
            programListView.BeginUpdate();
            programListView.Items.Clear();
            // NOTE: iconImageList is cleared by LoadPrograms on full reload.
            // Do NOT clear it here — search-filter calls reuse already-loaded icons via _iconKeyMap.

            foreach (var prog in programs)
            {
                var item = new ListViewItem(prog.Name) { Tag = prog };

                try
                {
                    string src = prog.IconPath ?? prog.ExePath;
                    if (!string.IsNullOrEmpty(src))
                    {
                        if (src.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                        {
                            string cacheKey = src.ToLowerInvariant();
                            if (!_iconKeyMap.TryGetValue(cacheKey, out string imageKey))
                            {
                                using (var bmp = ExtractShellItemBitmap(src, 48))
                                {
                                    if (bmp != null)
                                    {
                                        imageKey = _iconKeyIdx.ToString();
                                        iconImageList.Images.Add(imageKey, bmp);
                                        _iconKeyMap[cacheKey] = imageKey;
                                        _iconKeyIdx++;
                                    }
                                }
                            }
                            if (imageKey != null)
                                item.ImageKey = imageKey;
                        }
                        else
                        {
                            string file     = src.Split(',')[0].Trim('"').Trim();
                            string cacheKey = (file ?? "").ToLowerInvariant();

                            if (!_iconKeyMap.TryGetValue(cacheKey, out string imageKey) && File.Exists(file))
                            {
                                // Load the icon once and cache its key for future filter calls
                                using (var icon = Icon.ExtractAssociatedIcon(file))
                                {
                                    if (icon != null)
                                    {
                                        imageKey = _iconKeyIdx.ToString();
                                        iconImageList.Images.Add(imageKey, icon.ToBitmap());
                                        _iconKeyMap[cacheKey] = imageKey;
                                        _iconKeyIdx++;
                                    }
                                }
                            }

                            if (imageKey != null)
                                item.ImageKey = imageKey;
                        }
                    }
                }
                catch { }

                programListView.Items.Add(item);
            }
            programListView.EndUpdate();
        }

        // =====================================================================
        //  SEARCH FILTER
        // =====================================================================
        private void SearchBox_TextChanged(object sender, EventArgs e)
        {
            if (_searchDebounceTimer != null)
            {
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
            else
            {
                ApplySearchFilter();
            }
        }

        private void ApplySearchFilter()
        {
            string q = searchBox.Text.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(q))
            {
                PopulateListView(allPrograms);
                if (searchBox == null || !searchBox.Focused)
                {
                    FocusProgramListFirstItem();
                }
            }
            else
            {
                var filtered = allPrograms
                    .Where(p => p.Name.ToLowerInvariant().Contains(q))
                    .ToList();
                PopulateListView(filtered);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _isClosing = true;
            try { _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null; } catch { }
            try { _searchDebounceTimer?.Stop(); _searchDebounceTimer?.Dispose(); _searchDebounceTimer = null; } catch { }
            try { _iconKeyMap.Clear(); } catch { }
            try { iconImageList?.Images.Clear(); iconImageList?.Dispose(); iconImageList = null; } catch { }
            base.OnFormClosed(e);
        }

        // =====================================================================
        //  ADD SELECTED → RESULT
        // =====================================================================
        private void AddButton_Click(object sender, EventArgs e)
        {
            if (programListView.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "Please select at least one program.", "No Selection",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SelectedPrograms.Clear();

            foreach (ListViewItem item in programListView.SelectedItems)
            {
                var prog = item.Tag as ProgramEntry;
                if (prog == null) continue;

                string iconBase64 = null;
                try
                {
                    string src = prog.IconPath ?? prog.ExePath;
                    if (!string.IsNullOrEmpty(src))
                    {
                        if (src.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                        {
                            using (var bmp = ExtractShellItemBitmap(src, 256))
                            {
                                if (bmp != null)
                                {
                                    using (var ms = new MemoryStream())
                                    {
                                        bmp.Save(ms, ImageFormat.Png);
                                        iconBase64 = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                                    }
                                }
                            }
                        }
                        else
                        {
                            string file = src.Split(',')[0].Trim('"').Trim();
                            if (File.Exists(file))
                            {
                                using (var icon = Icon.ExtractAssociatedIcon(file))
                                {
                                    if (icon != null)
                                    {
                                        using (var bmp = icon.ToBitmap())
                                        using (var ms = new MemoryStream())
                                        {
                                            bmp.Save(ms, ImageFormat.Png);
                                            iconBase64 = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }

                SelectedPrograms.Add(new SelectedProgramResult
                {
                    Name = prog.Name,
                    Path = prog.ExePath,
                    Icon = iconBase64
                });
            }

            this.DialogResult = DialogResult.OK;
            this.Close();
        }
    }
}
