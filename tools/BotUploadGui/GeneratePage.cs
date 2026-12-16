using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;

namespace BotPlay.Tools
{
    /// <summary>
    /// 生成分頁: 選譜面 → 勾難度 → 選模型 → 生成 .bsor.
    /// 直接呼叫 ApModelTool 的遊戲外生成器 (StandaloneGenerate), 和命令列 "ApModelTool generate" 是同一份程式.
    /// </summary>
    sealed class GeneratePage : UserControl
    {
        sealed class MapInfo
        {
            public string Folder, Song, Artist, Mapper;
            public DateTime Modified;
            public bool Wip;
            public List<(string mode, string diff)> Diffs = new List<(string, string)>();
            public string SearchText;
        }

        sealed class ModelItem { public string Path, Name; public override string ToString() => Name; }

        static readonly string[] DiffOrder = { "Easy", "Normal", "Hard", "Expert", "ExpertPlus" };

        readonly TextBox _game = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        readonly Button _gameBrowse = new Button { Text = "選…", AutoSize = true };
        readonly TextBox _search = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "搜尋歌名 / 歌手 / 譜師 / 譜面代碼" };
        readonly Label _count = new Label { AutoSize = true, ForeColor = Color.DimGray, Anchor = AnchorStyles.Left };
        readonly ListView _maps = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, Dock = DockStyle.Fill, HideSelection = false, ShowItemToolTips = true };
        readonly Label _selected = new Label { AutoSize = true, MaximumSize = new Size(300, 0), Font = new Font("Microsoft JhengHei UI", 10f, FontStyle.Bold), Text = "← 先選一張譜" };
        readonly CheckedListBox _diffs = new CheckedListBox { Width = 290, Height = 105, CheckOnClick = true, IntegralHeight = false };
        readonly ComboBox _model = new ComboBox { Width = 290, DropDownStyle = ComboBoxStyle.DropDownList };
        readonly CheckBox _left = new CheckBox { Text = "左手模式 (左右手對調)", AutoSize = true };
        readonly CheckBox _na = new CheckBox { Text = "無箭頭 (No Arrows)", AutoSize = true };
        readonly ComboBox _nf = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        readonly TextBox _outDir = new TextBox { Width = 250 };
        readonly Button _outBrowse = new Button { Text = "…", Width = 32 };
        readonly Button _go = new Button { Text = "生成", AutoSize = true, Font = new Font("Microsoft JhengHei UI", 11f, FontStyle.Bold), Padding = new Padding(16, 2, 16, 2) };
        readonly TextBox _log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window, Font = new Font("Consolas", 9f) };

        List<MapInfo> _all = new List<MapInfo>();
        public bool Busy { get; private set; }
        /// <summary>生成完成 (參數 = 輸出資料夾)</summary>
        public event Action<string> Generated;

        public GeneratePage()
        {
            _maps.Columns.Add("歌曲", 280);
            _maps.Columns.Add("歌手", 150);
            _maps.Columns.Add("譜師", 130);
            _maps.Columns.Add("加入時間", 110);

            // 上方: 遊戲資料夾 + 搜尋
            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 2, Padding = new Padding(8, 8, 8, 4) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.Controls.Add(new Label { Text = "Beat Saber 資料夾:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            top.Controls.Add(_game, 1, 0);
            top.Controls.Add(_gameBrowse, 2, 0);
            top.Controls.Add(new Label { Text = "搜尋譜面:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
            top.Controls.Add(_search, 1, 1);
            top.Controls.Add(_count, 2, 1);

            // 右側: 選項
            var opts = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(8, 4, 8, 4) };
            opts.Controls.Add(_selected);
            opts.Controls.Add(Caption("難度 (可以勾多個):"));
            opts.Controls.Add(_diffs);
            opts.Controls.Add(Caption("模型:"));
            opts.Controls.Add(_model);
            opts.Controls.Add(Caption("選項:"));
            opts.Controls.Add(_left);
            opts.Controls.Add(_na);
            _nf.Items.AddRange(new object[] { "No Fail: 自動 (整人譜才開)", "No Fail: 開", "No Fail: 關" });
            _nf.SelectedIndex = 0;
            opts.Controls.Add(_nf);
            opts.Controls.Add(Caption("存到 (預設是遊戲的回放資料夾):"));
            var outRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            outRow.Controls.Add(_outDir); outRow.Controls.Add(_outBrowse);
            opts.Controls.Add(outRow);
            _go.Margin = new Padding(3, 14, 3, 3);
            opts.Controls.Add(_go);
            opts.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.DimGray, Margin = new Padding(3, 8, 3, 3),
                Text = "只有自訂譜可以生成 (OST 譜不行)。WIP 譜可以生成來看, 但 BeatLeader 上沒有, 不能上傳。"
            });

            var mid = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
            mid.Panel1.Controls.Add(_maps);
            mid.Panel2.Controls.Add(opts);
            mid.SizeChanged += (s, e) => { int d = mid.Width - 330; if (d > 200) mid.SplitterDistance = d; };

            var outer = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            outer.Panel1.Controls.Add(mid);
            outer.Panel2.Controls.Add(_log);
            outer.SizeChanged += (s, e) => { int d = outer.Height - 120; if (d > 150) outer.SplitterDistance = d; };

            Controls.Add(outer);
            Controls.Add(top);

            _gameBrowse.Click += (s, e) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "選擇 Beat Saber 安裝資料夾", UseDescriptionForTitle = true };
                if (Directory.Exists(_game.Text)) dlg.SelectedPath = _game.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) { _game.Text = dlg.SelectedPath; LoadGame(); }
            };
            _game.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; LoadGame(); } };
            _outBrowse.Click += (s, e) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "生成的回放要存在哪裡", UseDescriptionForTitle = true };
                if (Directory.Exists(_outDir.Text)) dlg.SelectedPath = _outDir.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) _outDir.Text = dlg.SelectedPath;
            };
            _search.TextChanged += (s, e) => FillMaps();
            _maps.SelectedIndexChanged += (s, e) => ShowSelected();
            _diffs.ItemCheck += (s, e) => BeginInvoke(new Action(UpdateGoButton));
            _go.Click += async (s, e) => await GenerateAsync();

            var st = AppSettings.Current;
            _game.Text = Directory.Exists(st.GameDir) ? st.GameDir : GameDirs.FindBeatSaber() ?? "";
            _left.Checked = st.LeftHanded;
            _na.Checked = st.NoArrows;
            HandleCreated += (s, e) => LoadGame();
        }

        static Label Caption(string t) => new Label { Text = t, AutoSize = true, Margin = new Padding(3, 7, 3, 1), ForeColor = Color.DimGray };

        public void SaveTo(AppSettings st)
        {
            st.GameDir = _game.Text.Trim();
            st.Model = (_model.SelectedItem as ModelItem)?.Path ?? st.Model;
            st.OutDir = _outDir.Text.Trim();
            st.LeftHanded = _left.Checked;
            st.NoArrows = _na.Checked;
        }

        // ---------- 讀遊戲: 譜面清單 + 模型 ----------

        async void LoadGame()
        {
            string game = _game.Text.Trim();
            if (!Directory.Exists(game)) { Log("找不到 Beat Saber 資料夾, 請按「選…」指定."); return; }

            var st = AppSettings.Current;
            string defOut = GameDirs.ReplayFolder(game);
            _outDir.Text = !string.IsNullOrWhiteSpace(st.OutDir) && Directory.Exists(st.OutDir) ? st.OutDir : defOut;
            LoadModels(game);

            _count.Text = "讀取中…";
            _all = await Task.Run(() => ScanMaps(game));
            FillMaps();
            Log($"找到 {_all.Count} 張自訂譜, {_model.Items.Count} 個模型.");
        }

        void LoadModels(string game)
        {
            _model.Items.Clear();
            string dir = GameDirs.ModelsFolder(game);
            if (Directory.Exists(dir))
            {
                foreach (var d in Directory.GetDirectories(dir).OrderBy(x => x))
                    if (File.Exists(Path.Combine(d, "model.json"))) _model.Items.Add(new ModelItem { Path = d, Name = Path.GetFileName(d) });
                foreach (var f in Directory.GetFiles(dir, "*.apmodel").OrderBy(x => x))
                    _model.Items.Add(new ModelItem { Path = f, Name = Path.GetFileName(f) });
            }
            // 預設: 上次用的 → 遊戲裡 BotPlay 目前選的 → 最後一個
            string want = AppSettings.Current.Model;
            if (want == null)
            {
                try
                {
                    var bs = JObject.Parse(File.ReadAllText(Path.Combine(game, "UserData", "BotPlay", "settings.json")));
                    string sel = ((string)bs["selectedModel"])?.TrimEnd('/', '\\');
                    if (!string.IsNullOrEmpty(sel)) want = Path.Combine(dir, sel);
                }
                catch { }
            }
            var pick = _model.Items.Cast<ModelItem>().FirstOrDefault(m => string.Equals(Path.GetFullPath(m.Path), want == null ? "" : Path.GetFullPath(want), StringComparison.OrdinalIgnoreCase));
            if (pick != null) _model.SelectedItem = pick;
            else if (_model.Items.Count > 0) _model.SelectedIndex = _model.Items.Count - 1;
        }

        static List<MapInfo> ScanMaps(string game)
        {
            var list = new List<MapInfo>();
            foreach (var (root, wip) in new[] { ("CustomLevels", false), ("CustomWIPLevels", true) })
            {
                string dir = Path.Combine(game, "Beat Saber_Data", root);
                if (!Directory.Exists(dir)) continue;
                foreach (var d in Directory.GetDirectories(dir))
                {
                    var m = ReadInfo(d);
                    if (m == null || m.Diffs.Count == 0) continue;
                    m.Wip = wip;
                    list.Add(m);
                }
            }
            return list.OrderByDescending(m => m.Modified).ToList();
        }

        static MapInfo ReadInfo(string folder)
        {
            string path = Path.Combine(folder, "Info.dat");
            if (!File.Exists(path)) path = Path.Combine(folder, "info.dat");
            if (!File.Exists(path)) return null;
            try
            {
                var o = JObject.Parse(File.ReadAllText(path));
                var m = new MapInfo { Folder = folder, Modified = Directory.GetCreationTime(folder) };
                if (o["difficultyBeatmaps"] is JArray v4)
                {
                    m.Song = (string)o["song"]?["title"]; m.Artist = (string)o["song"]?["author"];
                    var mappers = new HashSet<string>();
                    foreach (var d in v4)
                    {
                        m.Diffs.Add(((string)d["characteristic"], (string)d["difficulty"]));
                        foreach (var x in d["beatmapAuthors"]?["mappers"] as JArray ?? new JArray()) mappers.Add((string)x);
                    }
                    m.Mapper = string.Join(", ", mappers);
                }
                else
                {
                    m.Song = (string)o["_songName"]; m.Artist = (string)o["_songAuthorName"]; m.Mapper = (string)o["_levelAuthorName"];
                    string sub = (string)o["_songSubName"];
                    if (!string.IsNullOrWhiteSpace(sub)) m.Song += " " + sub;
                    foreach (var s in o["_difficultyBeatmapSets"] as JArray ?? new JArray())
                        foreach (var d in s["_difficultyBeatmaps"] as JArray ?? new JArray())
                            m.Diffs.Add(((string)s["_beatmapCharacteristicName"], (string)d["_difficulty"]));
                }
                m.Song = string.IsNullOrWhiteSpace(m.Song) ? Path.GetFileName(folder) : m.Song.Trim();
                m.SearchText = $"{m.Song} {m.Artist} {m.Mapper} {Path.GetFileName(folder)}".ToLowerInvariant();
                return m;
            }
            catch { return null; }
        }

        void FillMaps()
        {
            string q = _search.Text.Trim().ToLowerInvariant();
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var shown = _all.Where(m => words.All(w => m.SearchText.Contains(w))).Take(500).ToList();
            _maps.BeginUpdate();
            _maps.Items.Clear();
            foreach (var m in shown)
            {
                var it = new ListViewItem(m.Wip ? "[WIP] " + m.Song : m.Song) { Tag = m, ToolTipText = m.Folder };
                it.SubItems.Add(m.Artist ?? "");
                it.SubItems.Add(m.Mapper ?? "");
                it.SubItems.Add(m.Modified.ToString("yyyy-MM-dd"));
                if (m.Wip) it.ForeColor = Color.Gray;
                _maps.Items.Add(it);
            }
            _maps.EndUpdate();
            int total = _all.Count(m => words.All(w => m.SearchText.Contains(w)));
            _count.Text = total > shown.Count ? $"{shown.Count}/{total} 張 (再打幾個字縮小範圍)" : $"{total} 張";
            ShowSelected();
        }

        MapInfo Selected => _maps.SelectedItems.Count > 0 ? _maps.SelectedItems[0].Tag as MapInfo : null;

        void ShowSelected()
        {
            var m = Selected;
            _diffs.Items.Clear();
            if (m == null) { _selected.Text = "← 先選一張譜"; UpdateGoButton(); return; }
            _selected.Text = m.Song + (string.IsNullOrEmpty(m.Mapper) ? "" : $"  ({m.Mapper})");
            var diffs = m.Diffs
                .OrderBy(d => d.mode == "Standard" ? 0 : 1).ThenBy(d => d.mode)
                .ThenBy(d => Array.IndexOf(DiffOrder, d.diff));
            foreach (var d in diffs) _diffs.Items.Add(d.mode == "Standard" ? d.diff : $"{d.mode} / {d.diff}");
            // 預設勾 Standard 最高難度
            int top = -1;
            for (int i = 0; i < _diffs.Items.Count; i++) if (!((string)_diffs.Items[i]).Contains('/')) top = i;
            if (top >= 0) _diffs.SetItemChecked(top, true);
            UpdateGoButton();
        }

        void UpdateGoButton()
        {
            int n = _diffs.CheckedItems.Count;
            _go.Text = n > 1 ? $"生成 ({n} 個難度)" : "生成";
            _go.Enabled = !Busy && Selected != null && n > 0 && _model.SelectedItem != null;
        }

        // ---------- 生成 ----------

        async Task GenerateAsync()
        {
            var map = Selected;
            var model = _model.SelectedItem as ModelItem;
            if (map == null || model == null || _diffs.CheckedItems.Count == 0) return;
            string game = _game.Text.Trim();
            string outDir = _outDir.Text.Trim();
            try { Directory.CreateDirectory(outDir); }
            catch (Exception ex) { MessageBox.Show(this, "存檔資料夾不能用: " + ex.Message, "生成"); return; }

            var jobs = _diffs.CheckedItems.Cast<string>().Select(s =>
            {
                var p = s.Split(" / ");
                return p.Length == 2 ? (mode: p[0], diff: p[1]) : (mode: "Standard", diff: s);
            }).ToList();
            bool left = _left.Checked, na = _na.Checked;
            string nf = _nf.SelectedIndex == 1 ? "on" : _nf.SelectedIndex == 2 ? "off" : "auto";

            SetBusy(true);
            int ok = 0;
            var oldOut = Console.Out; var oldErr = Console.Error;
            var writer = new LineWriter(line => BeginInvoke(new Action(() => Log("  " + line))));
            try
            {
                Console.SetOut(writer); Console.SetError(writer);
                foreach (var (mode, diff) in jobs)
                {
                    string modelName = Path.GetFileNameWithoutExtension(model.Path);
                    string file = Path.Combine(outDir, $"BotPlay_{FileTitle(map.Song, map.Folder)}_{(mode == "Standard" ? "" : mode + "_")}{diff}_{(Ascii(modelName) is var mn && mn.Length > 0 ? mn : "model")}{(left ? "_left" : "")}{(na ? "_NA" : "")}_{DateTime.Now:yyyyMMdd-HHmmss}.bsor");
                    var args = new List<string> { "generate", map.Folder, diff, model.Path, file, "--game", game, "--mode", mode };
                    if (left) args.Add("--left");
                    if (na) args.Add("--na");
                    args.Add("--nf"); args.Add(nf);
                    Log($"生成 {map.Song} [{(mode == "Standard" ? "" : mode + " ")}{diff}] 模型 {model.Name} …");
                    int rc;
                    try { rc = await Task.Run(() => StandaloneGenerate.Run(args.ToArray(), Opt)); }
                    catch (Exception ex) { rc = -1; Log("  失敗: " + ex.Message); }
                    writer.Flush();
                    if (rc == 0) ok++;
                }
            }
            finally
            {
                Console.SetOut(oldOut); Console.SetError(oldErr);
                SetBusy(false);
            }
            Log($"完成: {ok}/{jobs.Count} 個.");
            SaveTo(AppSettings.Current); AppSettings.Save();
            if (ok > 0) Generated?.Invoke(outDir);
        }

        static string Opt(string[] a, string name, string def)
        {
            int i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : def;
        }

        /// <summary>
        /// 回放檔名只用 ASCII: 有些回放播放器開不了中文 / 日文 / 特殊符號 (∞、零寬空格) 的檔名 (玩家自己的回放檔名是 ID + hash, 都是 ASCII).
        /// 歌名有非 ASCII 字時只留 ASCII 的部分, 前面加 BeatSaver 代碼 (資料夾 "key (歌名 - 譜師)"), 沒有代碼就用 "map".
        /// </summary>
        static string FileTitle(string song, string folder)
        {
            string ascii = Ascii(song);
            bool lost = (song ?? "").Any(c => c > 126);
            if (!lost && ascii.Length > 0) return ascii;
            var m = Regex.Match(Path.GetFileName(folder ?? ""), @"^([0-9a-fA-F]{1,8}) \(");
            string key = m.Success ? m.Groups[1].Value.ToLowerInvariant() : "map";
            return ascii.Length > 0 ? key + " " + ascii : key;
        }

        static string Ascii(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var c in s ?? "")
            {
                if (c < 32 || c > 126) { if (char.IsWhiteSpace(c)) sb.Append(' '); continue; }   // 其他非 ASCII (中日文、∞、零寬空格) 直接拿掉
                sb.Append(bad.Contains(c) ? '_' : c);
            }
            var r = Regex.Replace(sb.ToString(), @"\s+", " ").Trim(' ', '-', '_', '.');
            r = Regex.Replace(r, @"\(\s*\)|\[\s*\]", "").Trim(' ', '-', '_', '.');
            r = Regex.Replace(r, @"\s+", " ");
            return r.Length > 60 ? r.Substring(0, 60).TrimEnd(' ', '-', '_', '.') : r;
        }

        void SetBusy(bool b)
        {
            Busy = b;
            foreach (Control c in new Control[] { _game, _gameBrowse, _search, _maps, _diffs, _model, _left, _na, _outDir, _outBrowse }) c.Enabled = !b;
            UseWaitCursor = b;
            UpdateGoButton();
        }

        void Log(string s) => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");

        /// <summary>把生成器的 Console 輸出逐行轉給畫面.</summary>
        sealed class LineWriter : TextWriter
        {
            readonly Action<string> _onLine;
            readonly StringBuilder _buf = new StringBuilder();
            public LineWriter(Action<string> onLine) { _onLine = onLine; }
            public override Encoding Encoding => Encoding.UTF8;
            public override void Write(char c)
            {
                lock (_buf)
                {
                    if (c == '\n') { var l = _buf.ToString().TrimEnd('\r'); _buf.Clear(); if (l.Length > 0) _onLine(l); }
                    else _buf.Append(c);
                }
            }
            public override void Flush()
            {
                lock (_buf) { if (_buf.Length > 0) { _onLine(_buf.ToString()); _buf.Clear(); } }
            }
        }
    }
}
