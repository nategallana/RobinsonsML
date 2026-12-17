
namespace RobinsonMallLinkingWBOX
{
    partial class frmMallLinking
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            this.components = new System.ComponentModel.Container();
            System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(frmMallLinking));
            this.contextMenuStrip1 = new System.Windows.Forms.ContextMenuStrip(this.components);
            this.syncStatusToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.syncNowToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.toolStripSeparator1 = new System.Windows.Forms.ToolStripSeparator();
            this.eODToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.dateRangeToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.configurationToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.viewDataSentToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.exitToolStripMenuItem = new System.Windows.Forms.ToolStripMenuItem();
            this.notifyIcon1 = new System.Windows.Forms.NotifyIcon(this.components);
            this.backgroundWorker1 = new System.ComponentModel.BackgroundWorker();
            this.ScenarioTimer = new System.Windows.Forms.Timer(this.components);
            this.contextMenuStrip1.SuspendLayout();
            this.SuspendLayout();
            // 
            // contextMenuStrip1
            // 
            this.contextMenuStrip1.Items.AddRange(new System.Windows.Forms.ToolStripItem[] {
            this.syncStatusToolStripMenuItem,
            this.syncNowToolStripMenuItem,
            this.toolStripSeparator1,
            this.eODToolStripMenuItem,
            this.dateRangeToolStripMenuItem,
            this.configurationToolStripMenuItem,
            this.viewDataSentToolStripMenuItem,
            this.exitToolStripMenuItem});
            this.contextMenuStrip1.Name = "contextMenuStrip1";
            this.contextMenuStrip1.Size = new System.Drawing.Size(240, 186);
            // 
            // syncStatusToolStripMenuItem
            // 
            this.syncStatusToolStripMenuItem.Enabled = false;
            this.syncStatusToolStripMenuItem.Name = "syncStatusToolStripMenuItem";
            this.syncStatusToolStripMenuItem.Size = new System.Drawing.Size(239, 22);
            this.syncStatusToolStripMenuItem.Text = "XML Sync: Initializing...";
            // 
            // syncNowToolStripMenuItem
            // 
            this.syncNowToolStripMenuItem.Name = "syncNowToolStripMenuItem";
            this.syncNowToolStripMenuItem.Size = new System.Drawing.Size(239, 22);
            this.syncNowToolStripMenuItem.Text = "Sync XML Now";
            this.syncNowToolStripMenuItem.Click += new System.EventHandler(this.syncNowToolStripMenuItem_Click);
            // 
            // toolStripSeparator1
            // 
            this.toolStripSeparator1.Name = "toolStripSeparator1";
            this.toolStripSeparator1.Size = new System.Drawing.Size(236, 6);
            // 
            // eODToolStripMenuItem
            // 
            this.eODToolStripMenuItem.Name = "eODToolStripMenuItem";
            this.eODToolStripMenuItem.Size = new System.Drawing.Size(180, 22);
            this.eODToolStripMenuItem.Text = "EOD";
            this.eODToolStripMenuItem.Click += new System.EventHandler(this.eODToolStripMenuItem_Click);
            // 
            // dateRangeToolStripMenuItem
            // 
            this.dateRangeToolStripMenuItem.Name = "dateRangeToolStripMenuItem";
            this.dateRangeToolStripMenuItem.Size = new System.Drawing.Size(180, 22);
            this.dateRangeToolStripMenuItem.Text = "Date Range";
            this.dateRangeToolStripMenuItem.Click += new System.EventHandler(this.dateRangeToolStripMenuItem_Click);
            // 
            // configurationToolStripMenuItem
            // 
            this.configurationToolStripMenuItem.Name = "configurationToolStripMenuItem";
            this.configurationToolStripMenuItem.Size = new System.Drawing.Size(180, 22);
            this.configurationToolStripMenuItem.Text = "Configuration";
            this.configurationToolStripMenuItem.Click += new System.EventHandler(this.configurationToolStripMenuItem_Click);
            // 
            // viewDataSentToolStripMenuItem
            // 
            this.viewDataSentToolStripMenuItem.Name = "viewDataSentToolStripMenuItem";
            this.viewDataSentToolStripMenuItem.Size = new System.Drawing.Size(180, 22);
            this.viewDataSentToolStripMenuItem.Text = "View Data Sent";
            this.viewDataSentToolStripMenuItem.Click += new System.EventHandler(this.viewDataSentToolStripMenuItem_Click);
            // 
            // exitToolStripMenuItem
            // 
            this.exitToolStripMenuItem.Name = "exitToolStripMenuItem";
            this.exitToolStripMenuItem.Size = new System.Drawing.Size(180, 22);
            this.exitToolStripMenuItem.Text = "Exit";
            this.exitToolStripMenuItem.Click += new System.EventHandler(this.exitToolStripMenuItem_Click);
            // 
            // notifyIcon1
            // 
            this.notifyIcon1.BalloonTipIcon = System.Windows.Forms.ToolTipIcon.Info;
            this.notifyIcon1.BalloonTipText = "Sample Text";
            this.notifyIcon1.BalloonTipTitle = "Running..";
            this.notifyIcon1.ContextMenuStrip = this.contextMenuStrip1;
            this.notifyIcon1.Icon = ((System.Drawing.Icon)(resources.GetObject("notifyIcon1.Icon")));
            this.notifyIcon1.Text = "RobMLWBOX";
            this.notifyIcon1.Visible = true;
            // 
            // ScenarioTimer
            // 
            this.ScenarioTimer.Tick += new System.EventHandler(this.ScenarioTimer_Tick);
            // 
            // frmMallLinking
            // 
            this.AutoScaleDimensions = new System.Drawing.SizeF(6F, 13F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.ClientSize = new System.Drawing.Size(178, 69);
            this.ControlBox = false;
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            this.Name = "frmMallLinking";
            this.ShowIcon = false;
            this.ShowInTaskbar = false;
            this.WindowState = System.Windows.Forms.FormWindowState.Minimized;
            this.FormClosing += new System.Windows.Forms.FormClosingEventHandler(this.frmMallLinking_FormClosing);
            this.Load += new System.EventHandler(this.frmMallLinking_Load);
            this.Resize += new System.EventHandler(this.frmMallLinking_Resize);
            this.contextMenuStrip1.ResumeLayout(false);
            this.ResumeLayout(false);

        }

        #endregion

        private System.Windows.Forms.ContextMenuStrip contextMenuStrip1;
        private System.Windows.Forms.ToolStripMenuItem syncStatusToolStripMenuItem;
        private System.Windows.Forms.ToolStripMenuItem syncNowToolStripMenuItem;
        private System.Windows.Forms.ToolStripSeparator toolStripSeparator1;
        private System.Windows.Forms.ToolStripMenuItem dateRangeToolStripMenuItem;
        private System.Windows.Forms.ToolStripMenuItem configurationToolStripMenuItem;
        private System.Windows.Forms.ToolStripMenuItem exitToolStripMenuItem;
        private System.Windows.Forms.NotifyIcon notifyIcon1;
        private System.Windows.Forms.ToolStripMenuItem eODToolStripMenuItem;
        private System.Windows.Forms.ToolStripMenuItem viewDataSentToolStripMenuItem;
        private System.ComponentModel.BackgroundWorker backgroundWorker1;
        private System.Windows.Forms.Timer ScenarioTimer;
    }
}

