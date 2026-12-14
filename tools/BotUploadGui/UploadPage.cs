using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using BotPlay.Core;

namespace BotPlay.Tools
{
    /// <summary>
    /// 上傳分頁: 選資料夾 → 勾選 → 選 / 輸入 bot 帳號 → 上傳.
    /// 帳號可以存好幾個 (Accounts: 密碼用 Windows 帳號加密存在這台電腦), 下拉選單切換; 和 BotWeb 共用.
    /// </summary>
    sealed class UploadPage : UserControl
    {
        sealed class Entry { public string Path; public BsorReplay Info; public string Problem; public bool Done; }

        readonly TextBox _folder = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        readonly Button _browse = new Button { Text = "選資料夾…", AutoSize = true };
        readonly Button _addFiles = new Button { Text = "加入檔案…", AutoSize = true };
        readonly Button _rescan = new Button { Text = "重新整理", AutoSize = true };
        readonly CheckBox _hideBad = new CheckBox { Text = "隱藏不能上傳的檔案", Checked = true, AutoSize = true };
        readonly ListView _list = new ListView { View = View.Details, CheckBoxes = true, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false, ShowItemToolTips = true };
        readonly ComboBox _login = new ComboBox { Width = 180, DropDownStyle = ComboBoxStyle.DropDown };
        readonly TextBox _password = new TextBox { Width = 160, UseSystemPasswordChar = true };
        readonly CheckBox _remember = new CheckBox { Text = "記住", Checked = true, AutoSize = true, Margin = new Padding(6, 6, 3, 3) };
        readonly Button _forget = new Button { Text = "刪除帳號", AutoSize = true };
        readonly Button _upload = new Button { Text = "上傳勾選的", AutoSize = true, Font = new Font("Microsoft JhengHei UI", 10f, FontStyle.Bold) };
        readonly Label _status = new Label { AutoSize = true, ForeColor = Color.DimGray, Text = "尚未登入" };
        readonly TextBox _log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = SystemColors.Window };

        readonly List<Entry> _entries = new List<Entry>();
        readonly List<string> _extraFiles = new List<string>();
        Uploader.Session _session;
        public bool Busy { get; private set; }

        public UploadPage()
        {
            _list.Columns.Add("歌曲", 260);
            _list.Columns.Add("難度", 110);
            _list.Columns.Add("本機分數", 80, HorizontalAlignment.Right);
            _list.Columns.Add("狀態", 420);

            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 6, Padding = new Padding(8, 8, 8, 0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.Controls.Add(new Label { Text = "回放資料夾:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            top.Controls.Add(_folder, 1, 0);
            top.Controls.Add(_browse, 2, 0);
            top.Controls.Add(_addFiles, 3, 0);
            top.Controls.Add(_rescan, 4, 0);
            top.Controls.Add(_hideBad, 5, 0);

            var acct = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 6, 8, 6), WrapContents = false };
            acct.Controls.Add(new Label { Text = "bot 帳號 (Login):", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            acct.Controls.Add(_login);
            acct.Controls.Add(new Label { Text = "密碼:", AutoSize = true, Margin = new Padding(12, 7, 3, 3) });
            acct.Controls.Add(_password);
            acct.Controls.Add(_remember);
            acct.Controls.Add(_forget);
            acct.Controls.Add(_upload);
            _status.Margin = new Padding(12, 9, 3, 3);
            acct.Controls.Add(_status);

            var hint = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = 40, Padding = new Padding(10, 2, 10, 0), ForeColor = Color.DimGray,
                Text = "只會列出 BotPlay 生成、而且 BeatLeader 收得下的回放。勾「記住」的帳號密碼用 Windows 帳號加密存在這台電腦, 下拉選單切換 (和網頁版共用)。\n" +
                       "BeatLeader 每個 IP 每天只能登入失敗 10 次: 密碼錯了請先確認再試, 工具不會自動重試。"
            };

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 330 };
            split.Panel1.Controls.Add(_list);
            split.Panel2.Controls.Add(_log);

            Controls.Add(split);
            Controls.Add(hint);
            Controls.Add(acct);
            Controls.Add(top);

            _browse.Click += (s, e) => BrowseFolder();
            _addFiles.Click += (s, e) => AddFiles();
            _rescan.Click += (s, e) => Rescan();
            _hideBad.CheckedChanged += (s, e) => Fill();
            _folder.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Rescan(); } };
            _password.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _ = UploadAsync(); } };
            _list.ItemCheck += (s, e) =>
            {
                // 不能上傳 / 已上傳的不給勾
                if (_list.Items[e.Index].Tag is Entry en && (en.Problem != null || en.Done)) e.NewValue = CheckState.Unchecked;
            };
            _list.ItemChecked += (s, e) => UpdateUploadButton();
            _upload.Click += async (s, e) => await UploadAsync();

            _login.TextChanged += (s, e) => UpdatePasswordHint();
            _forget.Click += (s, e) =>
            {
                string l = _login.Text.Trim();
                if (!Accounts.Logins().Contains(l)) return;
                if (MessageBox.Show(this, $"刪除存好的帳號 {l}？", "刪除帳號", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                Accounts.Remove(l);
                LoadAccounts();
            };

            var st = AppSettings.Current;
            LoadAccounts();
            if (_login.Text.Length == 0) _login.Text = st.Login ?? "";
            _folder.Text = Directory.Exists(st.Folder) ? st.Folder : GameDirs.ReplayFolder(GameDirs.FindBeatSaber()) ?? "";
            Rescan();
        }

        void LoadAccounts()
        {
            _login.Items.Clear();
            foreach (var l in Accounts.Logins()) _login.Items.Add(l);
            _login.Text = Accounts.Selected ?? "";
            UpdatePasswordHint();
        }

        void UpdatePasswordHint()
        {
            bool saved = Accounts.Logins().Contains(_login.Text.Trim());
            _password.PlaceholderText = saved ? "(已存, 可留空)" : "";
            _forget.Enabled = saved && !Busy;
        }

        public void SaveTo(AppSettings st) { st.Login = _login.Text.Trim(); st.Folder = _folder.Text.Trim(); }
        public void DisposeSession() => _session?.Dispose();

        /// <summary>生成分頁做完回放後呼叫: 切到那個資料夾並重新掃描.</summary>
        public void ShowFolder(string dir)
        {
            if (Busy) return;
            if (!string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(_folder.Text.Length > 0 ? _folder.Text : dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                _folder.Text = dir;
            Rescan();
        }

        // ---------- 檔案 ----------

        void BrowseFolder()
        {
            using var dlg = new FolderBrowserDialog { Description = "選擇放 BotPlay 回放 (.bsor) 的資料夾", UseDescriptionForTitle = true };
            if (Directory.Exists(_folder.Text)) dlg.SelectedPath = _folder.Text;
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            _folder.Text = dlg.SelectedPath;
            Rescan();
        }

        void AddFiles()
        {
            using var dlg = new OpenFileDialog { Filter = "BeatLeader 回放 (*.bsor)|*.bsor", Multiselect = true, Title = "加入回放" };
            if (Directory.Exists(_folder.Text)) dlg.InitialDirectory = _folder.Text;
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            foreach (var f in dlg.FileNames) if (!_extraFiles.Contains(f)) _extraFiles.Add(f);
            Rescan();
        }

        void Rescan()
        {
            if (Busy) return;
            var done = new HashSet<string>(_entries.Where(x => x.Done).Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
            _entries.Clear();
            var inputs = new List<string>();
            if (!string.IsNullOrWhiteSpace(_folder.Text)) inputs.Add(_folder.Text.Trim());
            inputs.AddRange(_extraFiles);
            foreach (var f in Uploader.CollectFiles(inputs).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string why = Uploader.Check(f, false, out var info);
                _entries.Add(new Entry { Path = f, Info = info, Problem = why, Done = done.Contains(f) });
            }
            // 新的排前面
            _entries.Sort((a, b) => File.GetLastWriteTime(b.Path).CompareTo(File.GetLastWriteTime(a.Path)));
            Fill();
            int good = _entries.Count(x => x.Problem == null);
            Log($"掃描到 {_entries.Count} 份 .bsor, 可上傳 {good} 份.");
            // 不能上傳的原因統計 (清單預設隱藏它們, 這裡交代一下為什麼是空的)
            foreach (var g in _entries.Where(x => x.Problem != null).GroupBy(x => Regex.Replace(x.Problem, @"\(版本號 .*? 伺服器不收\)", "")))
                Log($"    略過 {g.Count()} 份: {g.Key}");
        }

        void Fill()
        {
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var en in _entries)
            {
                if (_hideBad.Checked && en.Problem != null) continue;
                var it = new ListViewItem(en.Info?.songName ?? Path.GetFileName(en.Path)) { Tag = en, ToolTipText = en.Path };
                it.SubItems.Add(en.Info == null ? "" : en.Info.difficulty + (string.IsNullOrEmpty(en.Info.modifiers) ? "" : $" [{en.Info.modifiers}]"));
                it.SubItems.Add(en.Info == null ? "" : en.Info.score.ToString());
                it.SubItems.Add(en.Done ? "已上傳" : en.Problem ?? "可上傳");
                if (en.Problem != null || en.Done) it.ForeColor = Color.Gray;
                _list.Items.Add(it);
            }
            _list.EndUpdate();
            UpdateUploadButton();
        }

        void UpdateUploadButton()
        {
            int n = _list.CheckedItems.Count;
            _upload.Text = n > 0 ? $"上傳勾選的 ({n})" : "上傳勾選的";
            _upload.Enabled = !Busy && n > 0;
        }

        // ---------- 上傳 ----------

        async Task UploadAsync()
        {
            if (Busy) return;
            var items = _list.CheckedItems.Cast<ListViewItem>().ToList();
            if (items.Count == 0) { MessageBox.Show(this, "先在列表裡勾選要上傳的回放。", "上傳"); return; }

            string login = _login.Text.Trim();
            string typed = _password.Text;
            string password = typed.Length > 0 ? typed : Accounts.Password(login);
            bool needLogin = _session == null || !_session.LoggedIn || !string.Equals(_session.Login, login, StringComparison.Ordinal);
            if (needLogin && (login.Length == 0 || string.IsNullOrEmpty(password)))
            {
                MessageBox.Show(this, "請填 bot 帳號 (Developer Portal 上的 Login) 和密碼。", "上傳");
                return;
            }

            SetBusy(true);
            try
            {
                if (needLogin)
                {
                    _session?.Dispose();
                    _session = new Uploader.Session();
                    _status.Text = "登入中…";
                    Log($"登入 {login} …");
                    string err;
                    try { err = await _session.LoginAsync(login, password); }
                    catch (Exception ex) { err = "連不上 BeatLeader: " + ex.Message; }
                    if (err != null)
                    {
                        _status.Text = "登入失敗";
                        Log(err);
                        MessageBox.Show(this, err + "\n\n請確認帳號密碼再試。BeatLeader 每個 IP 每天只能失敗 10 次。", "登入失敗", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (typed.Length > 0 && _remember.Checked) Accounts.Put(login, typed);
                    else if (Accounts.Logins().Contains(login)) Accounts.Selected = login;
                    password = null;
                    _password.Clear();   // 登入後就不需要了
                    LoadAccounts(); _login.Text = login;
                    _status.Text = "已登入: " + login;
                    Log("登入成功.");
                    SaveTo(AppSettings.Current); AppSettings.Save();
                }

                int ok = 0, i = 0;
                foreach (var it in items)
                {
                    var en = (Entry)it.Tag;
                    i++;
                    it.SubItems[3].Text = $"上傳中… ({i}/{items.Count})";
                    it.EnsureVisible();
                    Uploader.Result r;
                    try { r = await _session.UploadAsync(en.Path, en.Info); }
                    catch (Exception ex) { r = new Uploader.Result { Message = "錯誤: " + ex.Message }; }
                    it.SubItems[3].Text = r.Message;
                    Log($"{en.Info.songName} {en.Info.difficulty}: {r.Message}");
                    if (r.Uploaded)
                    {
                        ok++; en.Done = true;
                        it.Checked = false; it.ForeColor = Color.SeaGreen;
                    }
                    else it.ForeColor = Color.Firebrick;
                    if (r.AuthLost)
                    {
                        _status.Text = "登入失效, 請重新輸入密碼";
                        MessageBox.Show(this, "登入失效了, 請重新輸入密碼再上傳。", "上傳", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                    }
                    await Task.Delay(1000);   // 別連發
                }
                Log($"完成: 上傳 {ok}/{items.Count} 份.");
            }
            finally { SetBusy(false); }
        }

        void SetBusy(bool b)
        {
            Busy = b;
            foreach (Control c in new Control[] { _browse, _addFiles, _rescan, _login, _password, _remember, _folder, _hideBad }) c.Enabled = !b;
            UpdatePasswordHint();
            UseWaitCursor = b;
            UpdateUploadButton();
        }

        void Log(string s) => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
    }
}
