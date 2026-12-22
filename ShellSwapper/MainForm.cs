using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ShellSwapper
{
    public partial class MainForm : Form
    {
        private const string RegistryKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        private const string ShellValueName = "Shell";

        public MainForm()
        {
            InitializeComponent();
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            CheckAdministrator();
            LoadCurrentShell();
            Log("Ready.");
        }

        private void CheckAdministrator()
        {
            bool isAdmin = IsRunningAsAdministrator();
            if (!isAdmin)
            {
                Log("CRITICAL: Application is NOT running as Administrator!");
                Log("Registry changes will likely fail.");
                MessageBox.Show("This application requires Administrator privileges to modify the Windows registry (HKEY_LOCAL_MACHINE).\n\nPlease restart the application as Administrator.", 
                    "Administrator Required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                Log("Status: Running with Administrative privileges.");
            }
        }

        private bool IsRunningAsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private void LoadCurrentShell()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RegistryKeyPath))
                {
                    if (key != null)
                    {
                        object value = key.GetValue(ShellValueName);
                        if (value != null)
                        {
                            txtShellPath.Text = value.ToString();
                            Log($"Current Shell: {value}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Error reading registry: {ex.Message}");
            }
        }

        private void btnBrowse_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.InitialDirectory = AppDomain.CurrentDomain.BaseDirectory;
                ofd.Filter = "Executables (*.exe)|*.exe|Batch Files (*.bat;*.cmd)|*.bat;*.cmd|All Files (*.*)|*.*";
                ofd.Title = "Select Custom Shell Application";
                if (ofd.ShowDialog() == DialogResult.OK)
                {
                    txtShellPath.Text = ofd.FileName;
                    Log($"Selected: {ofd.FileName}");
                }
            }
        }

        private void btnSetShell_Click(object sender, EventArgs e)
        {
            string path = txtShellPath.Text.Trim();

            if (string.IsNullOrEmpty(path))
            {
                MessageBox.Show("Please provide a path.", "Empty Path", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Append fullscreen flag if checked and not already present
            if (chkFullscreen.Checked && !path.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Simple heuristic: many apps use --fullscreen or /fullscreen
                // Since we don't know the exact app, we'll suggest adding it or add a common one.
                // For YouTube/Browsers, --kiosk or --fullscreen is common.
                if (!path.Contains("-fullscreen") && !path.Contains("--fullscreen") && !path.Contains("/fullscreen") && !path.Contains("--kiosk"))
                {
                    path += " --fullscreen";
                    Log("Note: Appended --fullscreen to the shell path.");
                }
            }

            // Simple validation that it exists if it contains a drive or backslash
            if (!path.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                string checkPath = path;
                if (path.StartsWith("\"") && path.EndsWith("\""))
                    checkPath = path.Substring(1, path.Length - 2);

                if (!File.Exists(checkPath))
                {
                    DialogResult result = MessageBox.Show($"Warning: The file '{checkPath}' was not found.\n\nSetting a non-existent shell may prevent Windows from starting properly.\n\nDo you want to proceed anyway?", 
                        "File Not Found", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    
                    if (result == DialogResult.No) return;
                }
            }

            DialogResult confirm = MessageBox.Show($"Are you sure you want to change the Windows Shell to:\n{path}?\n\nThis will disable the standard Windows Desktop (Taskbar/Icons) on next login.", 
                "Confirm Shell Change", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);

            if (confirm != DialogResult.OK) return;

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, true))
                {
                    if (key == null)
                    {
                        using (RegistryKey subKey = Registry.LocalMachine.CreateSubKey(RegistryKeyPath))
                        {
                            subKey.SetValue(ShellValueName, path);
                        }
                    }
                    else
                    {
                        key.SetValue(ShellValueName, path);
                    }
                }

                Log($"SUCCESS: Shell set to {path}");
                MessageBox.Show($"Windows Shell successfully updated to:\n{path}\n\nThe change will take effect after the next login.", 
                    "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Log($"FAILED: {ex.Message}");
                MessageBox.Show($"Failed to update registry: {ex.Message}\n\nMake sure you are running as Administrator.", 
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void btnRestoreExplorer_Click(object sender, EventArgs e)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, true))
                {
                    if (key != null)
                    {
                        key.SetValue(ShellValueName, "explorer.exe");
                        txtShellPath.Text = "explorer.exe";
                        Log("SUCCESS: Shell restored to explorer.exe");
                        MessageBox.Show("Windows Shell restored to default: explorer.exe", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"FAILED: {ex.Message}");
                MessageBox.Show($"Failed to restore shell: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Log(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            txtLog.AppendText($"[{timestamp}] {message}{Environment.NewLine}");
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
        }
    }
}
