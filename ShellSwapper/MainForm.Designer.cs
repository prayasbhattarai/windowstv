namespace ShellSwapper
{
    partial class MainForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        private void InitializeComponent()
        {
            this.txtShellPath = new System.Windows.Forms.TextBox();
            this.btnBrowse = new System.Windows.Forms.Button();
            this.btnSetShell = new System.Windows.Forms.Button();
            this.btnRestoreExplorer = new System.Windows.Forms.Button();
            this.chkFullscreen = new System.Windows.Forms.CheckBox();
            this.txtLog = new System.Windows.Forms.TextBox();
            this.lblWarning = new System.Windows.Forms.Label();
            this.lblPath = new System.Windows.Forms.Label();
            this.SuspendLayout();
            // 
            // txtShellPath
            // 
            this.txtShellPath.Location = new System.Drawing.Point(12, 110);
            this.txtShellPath.Name = "txtShellPath";
            this.txtShellPath.Size = new System.Drawing.Size(360, 23);
            this.txtShellPath.TabIndex = 0;
            // 
            // btnBrowse
            // 
            this.btnBrowse.Location = new System.Drawing.Point(378, 109);
            this.btnBrowse.Name = "btnBrowse";
            this.btnBrowse.Size = new System.Drawing.Size(75, 25);
            this.btnBrowse.TabIndex = 1;
            this.btnBrowse.Text = "Browse...";
            this.btnBrowse.UseVisualStyleBackColor = true;
            this.btnBrowse.Click += new System.EventHandler(this.btnBrowse_Click);
            // 
            // btnSetShell
            // 
            this.btnSetShell.BackColor = System.Drawing.Color.LightCoral;
            this.btnSetShell.FlatStyle = System.Windows.Forms.FlatStyle.Flat;
            this.btnSetShell.Font = new System.Drawing.Font("Segoe UI", 9F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
            this.btnSetShell.Location = new System.Drawing.Point(12, 170);
            this.btnSetShell.Name = "btnSetShell";
            this.btnSetShell.Size = new System.Drawing.Size(210, 40);
            this.btnSetShell.TabIndex = 2;
            this.btnSetShell.Text = "SET AS SHELL";
            this.btnSetShell.UseVisualStyleBackColor = false;
            this.btnSetShell.Click += new System.EventHandler(this.btnSetShell_Click);
            // 
            // btnRestoreExplorer
            // 
            this.btnRestoreExplorer.Location = new System.Drawing.Point(243, 170);
            this.btnRestoreExplorer.Name = "btnRestoreExplorer";
            this.btnRestoreExplorer.Size = new System.Drawing.Size(210, 40);
            this.btnRestoreExplorer.TabIndex = 3;
            this.btnRestoreExplorer.Text = "Restore Explorer";
            this.btnRestoreExplorer.UseVisualStyleBackColor = true;
            this.btnRestoreExplorer.Click += new System.EventHandler(this.btnRestoreExplorer_Click);
            // 
            // chkFullscreen
            // 
            this.chkFullscreen.AutoSize = true;
            this.chkFullscreen.Location = new System.Drawing.Point(12, 140);
            this.chkFullscreen.Name = "chkFullscreen";
            this.chkFullscreen.Size = new System.Drawing.Size(236, 19);
            this.chkFullscreen.TabIndex = 4;
            this.chkFullscreen.Text = "Start app in fullscreen mode (via shell)";
            this.chkFullscreen.UseVisualStyleBackColor = true;
            // 
            // txtLog
            // 
            this.txtLog.BackColor = System.Drawing.Color.Black;
            this.txtLog.BorderStyle = System.Windows.Forms.BorderStyle.None;
            this.txtLog.Font = new System.Drawing.Font("Consolas", 8.25F, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point);
            this.txtLog.ForeColor = System.Drawing.Color.Lime;
            this.txtLog.Location = new System.Drawing.Point(12, 220);
            this.txtLog.Multiline = true;
            this.txtLog.Name = "txtLog";
            this.txtLog.ReadOnly = true;
            this.txtLog.ScrollBars = System.Windows.Forms.ScrollBars.Vertical;
            this.txtLog.Size = new System.Drawing.Size(441, 100);
            this.txtLog.TabIndex = 5;
            // 
            // lblWarning
            // 
            this.lblWarning.BackColor = System.Drawing.Color.FromArgb(((int)(((byte)(255)))), ((int)(((byte)(255)))), ((int)(((byte)(192)))));
            this.lblWarning.BorderStyle = System.Windows.Forms.BorderStyle.FixedSingle;
            this.lblWarning.Font = new System.Drawing.Font("Segoe UI", 9F, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point);
            this.lblWarning.ForeColor = System.Drawing.Color.Maroon;
            this.lblWarning.Location = new System.Drawing.Point(12, 9);
            this.lblWarning.Name = "lblWarning";
            this.lblWarning.Padding = new System.Windows.Forms.Padding(5);
            this.lblWarning.Size = new System.Drawing.Size(441, 75);
            this.lblWarning.TabIndex = 6;
            this.lblWarning.Text = "WARNING: Changing the Windows shell replaces the desktop environment (Taskbar, Desktop icons). Your custom application will start instead of explorer.exe. Ensure you know how to restore it (this app or Task Manager) before proceeding!";
            // 
            // lblPath
            // 
            this.lblPath.AutoSize = true;
            this.lblPath.Location = new System.Drawing.Point(12, 92);
            this.lblPath.Name = "lblPath";
            this.lblPath.Size = new System.Drawing.Size(126, 15);
            this.lblPath.TabIndex = 7;
            this.lblPath.Text = "Custom Shell EXE Path:";
            // 
            // MainForm
            // 
            this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 15F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.ClientSize = new System.Drawing.Size(465, 332);
            this.Controls.Add(this.lblPath);
            this.Controls.Add(this.lblWarning);
            this.Controls.Add(this.txtLog);
            this.Controls.Add(this.chkFullscreen);
            this.Controls.Add(this.btnRestoreExplorer);
            this.Controls.Add(this.btnSetShell);
            this.Controls.Add(this.btnBrowse);
            this.Controls.Add(this.txtShellPath);
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.Name = "MainForm";
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Text = "Windows Shell Swapper";
            this.Load += new System.EventHandler(this.MainForm_Load);
            this.ResumeLayout(false);
            this.PerformLayout();

        }

        private System.Windows.Forms.TextBox txtShellPath;
        private System.Windows.Forms.Button btnBrowse;
        private System.Windows.Forms.Button btnSetShell;
        private System.Windows.Forms.Button btnRestoreExplorer;
        private System.Windows.Forms.CheckBox chkFullscreen;
        private System.Windows.Forms.TextBox txtLog;
        private System.Windows.Forms.Label lblWarning;
        private System.Windows.Forms.Label lblPath;
    }
}
