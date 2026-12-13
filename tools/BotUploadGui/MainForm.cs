using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace BotPlay.Tools
{
    static class GuiProgram
    {
        [STAThread]
        static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    /// <summary>BotPlay 工具: 「生成」分頁做回放, 「上傳」分頁把回放傳到 BeatLeader bot 帳號.</summary>
    sealed class MainForm : Form
    {
        readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 5) };
        readonly GeneratePage _generate = new GeneratePage { Dock = DockStyle.Fill };
        readonly UploadPage _upload = new UploadPage { Dock = DockStyle.Fill };

        public MainForm()
        {
            Text = "BotPlay 工具";
            Font = new Font("Microsoft JhengHei UI", 9.5f);
            ClientSize = new Size(980, 740);
            MinimumSize = new Size(760, 500);
            StartPosition = FormStartPosition.CenterScreen;

            var genTab = new TabPage("① 生成回放"); genTab.Controls.Add(_generate);
            var upTab = new TabPage("② 上傳到 BeatLeader"); upTab.Controls.Add(_upload);
            _tabs.TabPages.Add(genTab);
            _tabs.TabPages.Add(upTab);
            Controls.Add(_tabs);

            // 生成完 → 上傳分頁重新掃描, 並問要不要過去
            _generate.Generated += outDir =>
            {
                _upload.ShowFolder(outDir);
                if (MessageBox.Show(this, "回放已生成。要切到「上傳」分頁嗎？", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    _tabs.SelectedTab = upTab;
            };
            _tabs.Selecting += (s, e) => { if (_generate.Busy || _upload.Busy) e.Cancel = true; };
            FormClosing += (s, e) =>
            {
                if (_generate.Busy || _upload.Busy) { e.Cancel = true; return; }
                _generate.SaveTo(AppSettings.Current); _upload.SaveTo(AppSettings.Current);
                AppSettings.Save();
                _upload.DisposeSession();
            };
        }
    }

    /// <summary>只存路徑和帳號名稱, 不存密碼.</summary>
    sealed class AppSettings
    {
        public string Login, Folder, GameDir, Model, OutDir;
        public bool LeftHanded, NoArrows;

        static readonly string PathOnDisk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BotPlay", "BotUploadGui.json");
        public static readonly AppSettings Current = Load();

        static AppSettings Load()
        {
            try { if (File.Exists(PathOnDisk)) return JsonConvert.DeserializeObject<AppSettings>(File.ReadAllText(PathOnDisk)) ?? new AppSettings(); }
            catch { }
            return new AppSettings();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathOnDisk));
                File.WriteAllText(PathOnDisk, JsonConvert.SerializeObject(Current, Formatting.Indented));
            }
            catch { }
        }
    }

    /// <summary>找 Beat Saber 安裝位置 (Steam 各個遊戲庫).</summary>
    static class GameDirs
    {
        public static string FindBeatSaber()
        {
            var libs = new List<string>();
            try
            {
                var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (!string.IsNullOrEmpty(steam))
                {
                    libs.Add(steam);
                    var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf))
                        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                            libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                }
            }
            catch { }
            foreach (var lib in libs)
            {
                var dir = Path.Combine(lib, "steamapps", "common", "Beat Saber");
                if (File.Exists(Path.Combine(dir, "Beat Saber.exe"))) return Path.GetFullPath(dir);
            }
            return null;
        }

        /// <summary>遊戲內 BotPlay 存回放的地方, 生成的回放也放這裡 (遊戲裡看得到).</summary>
        public static string ReplayFolder(string game) => game == null ? null : Path.Combine(game, "UserData", "BeatLeader", "ReplayerCache");
        public static string ModelsFolder(string game) => game == null ? null : Path.Combine(game, "UserData", "BotPlay", "Models");
    }
}
