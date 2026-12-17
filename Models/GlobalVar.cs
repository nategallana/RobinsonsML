using RobinsonMallLinkingWBOX.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RobinsonMallLinkingWBOX.Models
{
    public class GlobalVar
    {
        public static SettingsWriter _settings = new SettingsWriter(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Application.StartupPath, "Settings"), false);
        public static Configuration _systemConfig = new Configuration();

        static string XML, cloudXml, host, uname, pword, dir, tname, terno, tempmdb, ssh, secpass, starttime, endtime = null;
        static bool useCloudXml = false;

        public static void InitializeConfiguration()
        {
            _systemConfig = _settings.Read<Configuration>("Configuration");
            if (_systemConfig != null)
            {
                XML = _systemConfig.XMLPath?.Trim() ?? string.Empty;
                cloudXml = _systemConfig.CloudXMLPath?.Trim() ?? string.Empty;
                useCloudXml = _systemConfig.UseCloudXML;
                host = _systemConfig.Host?.Trim() ?? string.Empty;
                uname = _systemConfig.Username?.Trim() ?? string.Empty;
                pword = _systemConfig.Password?.Trim() ?? string.Empty;
                dir = _systemConfig.Directory?.Trim() ?? string.Empty;
                tname = _systemConfig.TenantName?.Trim() ?? string.Empty;
                terno = _systemConfig.TerminalNo?.Trim() ?? string.Empty;
                tempmdb = _systemConfig.TempMDB?.Trim() ?? string.Empty;
                ssh = _systemConfig.SSHKey?.Trim() ?? string.Empty;
                secpass = _systemConfig.SecPass?.Trim();
                starttime = _systemConfig.StartTime?.Trim();
                endtime = _systemConfig.EndTime?.Trim();
            }
        }


        public static string XMLPath { get => XML; set => XML = value?.ToString() ?? string.Empty; }
        public static string CLOUDXMLPath { get => cloudXml; set => cloudXml = value?.ToString() ?? string.Empty; }
        public static bool USECLOUDXML { get => useCloudXml; set => useCloudXml = value; }
        public static string HOST { get => host; set => host = value?.ToString() ?? string.Empty; }
        public static string USERNAME { get => uname; set => uname = value.ToString(); }
        public static string PASSWORD { get => pword; set => pword = value.ToString(); }
        public static string DIRECTORY { get => dir; set => dir = value.ToString(); }
        public static string TENANTNAME { get => tname; set => tname = value.ToString(); }
        public static string TERMINALNO { get => terno; set => terno = value.ToString(); }
        public static string TEMPMDB { get => tempmdb; set => tempmdb = value.ToString(); }
        public static string SSH { get => ssh; set => ssh = value.ToString(); }
        public static bool SuccessSending { get; set; }
        public static bool SuccessSending2 { get; set; }
        public static bool ErrorSending { get; set; }
        public static int batchcount { get; set; }
        public static bool fromUnsent { get; set; }
        public static string SECPASS { get => secpass; set => secpass = value?.ToString(); }
        public static string STARTTIME { get => starttime; set => starttime = value?.ToString(); }
        public static string ENDTIME { get => endtime; set => endtime = value?.ToString(); }

        public static DateTime StartDate { get; set; } 
    }
}
