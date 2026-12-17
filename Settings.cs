using RobinsonMallLinkingWBOX.Helpers;
using RobinsonMallLinkingWBOX.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RobinsonMallLinkingWBOX
{
    public partial class Settings : Form
    {
        public SettingsWriter _settings = null;
        public static Configuration _systemConfig = new Configuration();

        static string XML, host, uname, pword, dir, tname, terno, tempmdb, ssh = null;

        public Settings()
        {
            InitializeComponent();
            _settings = new SettingsWriter(Path.Combine(Application.StartupPath, "Settings"), false);
            InitializeConfiguration();
        }

        //KIM_07042025
        public static void LoadSystemConfig()
        {
            var writer = new SettingsWriter(Path.Combine(Application.StartupPath, "Settings"), false);
            _systemConfig = writer.Read<Configuration>("Configuration");
        }
        private void btnSave_Click(object sender, EventArgs e)
        {
            _settings.Save<Configuration>(SystemConfiguration, "Configuration");
            GlobalVar.InitializeConfiguration();

            var result = MessageBox.Show(
                "Configuration has been saved successfully!\n\nWould you like to restart the application now?",
                "Notice",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information
            );

            if (result == DialogResult.Yes)
            {
                Application.Restart();
                System.Diagnostics.Process.Start(Application.ExecutablePath);
            }
            else
            {
                // Apply updated Cloud XML / fallback XMLOut settings immediately without restart
                var mainForm = Application.OpenForms.OfType<frmMallLinking>().FirstOrDefault();
                mainForm?.ReloadXmlConfigurationAndSync();
            }
        }

        private void btnBrowseCloudXML_Click(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select local Cloud XML sync directory";
                if (!string.IsNullOrWhiteSpace(txtCloudXML.Text) && Directory.Exists(txtCloudXML.Text))
                {
                    dlg.SelectedPath = txtCloudXML.Text;
                }
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    txtCloudXML.Text = dlg.SelectedPath;
                    chkUseCloudXML.Checked = true;
                }
            }
        }

        private void btnBrowseXML_Click(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select fallback XMLOut directory";
                if (!string.IsNullOrWhiteSpace(txtXML.Text) && Directory.Exists(txtXML.Text))
                {
                    dlg.SelectedPath = txtXML.Text;
                }
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    txtXML.Text = dlg.SelectedPath;
                }
            }
        }

        public void InitializeConfiguration()
        {
            _systemConfig = _settings.Read<Configuration>("Configuration");
            if (_systemConfig != null)
            {
                txtXML.Text = _systemConfig.XMLPath?.Trim() ?? string.Empty;
                txtCloudXML.Text = _systemConfig.CloudXMLPath?.Trim() ?? string.Empty;
                chkUseCloudXML.Checked = _systemConfig.UseCloudXML;
                txtHost.Text = _systemConfig.Host?.Trim() ?? string.Empty;
                txtUname.Text = _systemConfig.Username?.Trim() ?? string.Empty;
                txtPword.Text = _systemConfig.Password?.Trim() ?? string.Empty;
                txtDrctry.Text = _systemConfig.Directory?.Trim() ?? string.Empty;
                txtTenantName.Text = _systemConfig.TenantName?.Trim() ?? string.Empty;
                txtTerminal.Text = _systemConfig.TerminalNo?.Trim() ?? string.Empty;
                txtTempDB.Text = _systemConfig.TempMDB?.Trim() ?? string.Empty;
                txtSSHKey.Text = _systemConfig.SSHKey?.Trim() ?? string.Empty;
                txtsecpass.Text = _systemConfig.SecPass?.Trim() ?? string.Empty; // << your textbox


                // Safely parse, fallback to default time if empty
                TimeSpan startTime = TimeSpan.Zero;
                TimeSpan endTime = TimeSpan.Zero;

                TimeSpan.TryParse(_systemConfig.StartTime, out startTime);
                TimeSpan.TryParse(_systemConfig.EndTime, out endTime);

                dtpstart.Value = DateTime.Today.Add(startTime);
                dtpend.Value = DateTime.Today.Add(endTime);
            }
        }

        public Configuration SystemConfiguration
        {
            get
            {
                return new Configuration()
                {
                    XMLPath = txtXML.Text.Trim(),
                    CloudXMLPath = txtCloudXML.Text.Trim(),
                    UseCloudXML = chkUseCloudXML.Checked,
                    Host = txtHost.Text.Trim(),
                    Username = txtUname.Text.Trim(),
                    Password = txtPword.Text.Trim(),
                    Directory = txtDrctry.Text.Trim(),
                    TenantName = txtTenantName.Text.Trim(),
                    TerminalNo = txtTerminal.Text.Trim(),
                    TempMDB = txtTempDB.Text.Trim(),
                    SSHKey = txtSSHKey.Text.Trim(),
                    SecPass = txtsecpass.Text.Trim(), // << your textbox
                    StartTime = dtpstart.Value.TimeOfDay.ToString(@"hh\:mm\:ss"),
                    EndTime = dtpend.Value.TimeOfDay.ToString(@"hh\:mm\:ss")
                };
            }
        }

        public static string XMLPath { get => XML; set => XML = value.ToString(); }

        private void Settings_Load(object sender, EventArgs e)
        {

        }

        public static string HOST { get => host; set => host = value.ToString(); }
        public static string USERNAME { get => uname; set => uname = value.ToString(); }
        public static string PASSWORD { get => pword; set => pword = value.ToString(); }
        public static string DIRECTORY { get => dir; set => dir = value.ToString(); }
        public static string TENANTNAME { get => tname; set => tname = value.ToString(); }
        public static string TERMINALNO { get => terno; set => terno = value.ToString(); }
        public static string TEMPMDB { get => tempmdb; set => tempmdb = value.ToString(); } 
        public static string SSH { get => ssh; set => ssh = value.ToString(); }

    }
}
