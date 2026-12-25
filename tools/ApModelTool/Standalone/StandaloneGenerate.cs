using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BotPlay.Core;
using Newtonsoft.Json;
using UnityEngine;

namespace BotPlay.Tools
{
    /// <summary>
    /// 遊戲外生成回放: 讀譜面 + 模型 -> MotionGenerator (和遊戲內同一份程式) -> 寫 .bsor.
    /// 生成的檔案可以直接放進 BeatLeader 的回放資料夾在遊戲裡看.
    /// </summary>
    public static class StandaloneGenerate
    {
        public static int Run(string[] a, Func<string[], string, string, string> opt)
        {
            string mapArg = a[1], difficulty = a[2], modelPath = a[3], outPath = a[4];
            string gameDir = opt(a, "--game", @"D:\Steam\steamapps\common\Beat Saber");
            bool leftHanded = Array.IndexOf(a, "--left") >= 0;
            bool noArrows = Array.IndexOf(a, "--na") >= 0;
            Plugin.Log.verbose = Array.IndexOf(a, "--verbose") >= 0;
            if (Array.IndexOf(a, "--limit-knee") >= 0) HumanModel.LimitKneeAtLimit = true;   // debug
            if (Array.IndexOf(a, "--soft-limit") >= 0) HumanModel.LimitKneeAtLimit = false;   // debug: 限位前就開始軟壓縮 (舊版)
            string lkb = opt(a, "--lim-below", null); if (lkb != null) HumanModel.LimitKneeBelow = float.Parse(lkb, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string lov = opt(a, "--lim-over", null); if (lov != null) HumanModel.LimitOver = float.Parse(lov, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string hcl = opt(a, "--head-clear", null); if (hcl != null) MotionGenerator.HeadClear = float.Parse(hcl, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string hpb = opt(a, "--head-bias", null); if (hpb != null) MotionGenerator.HeadPushBias = float.Parse(hpb, System.Globalization.CultureInfo.InvariantCulture);   // debug: 躲頭推開方向的偏好 (0 = 舊版)
            if (Array.IndexOf(a, "--no-head-tilt") >= 0) NoteSwingPlanner.HeadTilt = false;   // debug: 預揮穿頭時不歪揮動方向 (舊版)
            string cos = opt(a, "--cut-offset", null); if (cos != null) NoteSwingPlanner.CutOffsetScale = float.Parse(cos, System.Globalization.CultureInfo.InvariantCulture);   // 切點偏離中心的習慣保留比例 (0 = 正中心)
            if (Array.IndexOf(a, "--no-deflect") >= 0) BombAvoider.Deflect = false;   // debug: 炸彈一律用躲避姿勢 (舊版)
            string fps = opt(a, "--fps", null); if (fps != null) MotionGenerator.Fps = float.Parse(fps, System.Globalization.CultureInfo.InvariantCulture);   // debug: 輸出幀率 (預設 144)
            string nz = opt(a, "--note-z0", null); if (nz != null) NoteSwingPlanner.NoteZ0 = float.Parse(nz, System.Globalization.CultureInfo.InvariantCulture);   // debug: 0.72 = 舊版
            string ny = opt(a, "--note-y", null); if (ny != null) BotPlayMath.NoteYAdjust = float.Parse(ny, System.Globalization.CultureInfo.InvariantCulture);   // debug: 0 = 舊版
            { var cl = opt(a, "--aim-contact-k", null); if (cl != null) PoseCalculator.AimContactK = float.Parse(cl, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 瞄準碰撞時刻的提前量常數   // debug: 對準方塊中心通過的時刻 (舊版)
            { var pk = opt(a, "--pin-slack", null); if (pk != null) PoseCalculator.PinSlack = float.Parse(pk, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 命中對準時沿揮刀方向不拉的範圍 (0 = 全拉)
            { var ss = opt(a, "--slow-swing", null); if (ss != null) SwingTemplates.SlowSwing = float.Parse(ss, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 間隔夠長時揮刀放慢成幾倍速 (1 = 不放慢)
            { var bl = opt(a, "--back-lean", null); if (bl != null) NoteSwingPlanner.BackLeanScale = float.Parse(bl, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 來回揮的習慣傾斜 (0 = 照箭頭正方向)
            { var lv = opt(a, "--lean-var", null); if (lv != null) NoteSwingPlanner.LeanVariation = float.Parse(lv, System.Globalization.CultureInfo.InvariantCulture); }   // debug
            { var lw = opt(a, "--loop-width", null); if (lw != null) NoteSwingPlanner.LoopWidth = float.Parse(lw, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 來回揮時去和回至少隔開幾度 (0 = 不管)
            { var ts = opt(a, "--turn-scale", null); if (ts != null) NoteSwingPlanner.TurnScale = float.Parse(ts, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 折返軌跡樣本照幾倍加 (0 = 不加)
            { var sv = opt(a, "--swing-var", null); if (sv != null) NoteSwingPlanner.SwingVariation = float.Parse(sv, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 每一刀之間的變化 (0 = 沒有)
            { var ps = opt(a, "--post-scale", null); if (ps != null) NoteSwingPlanner.PostScale = float.Parse(ps, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 收勢幅度縮放
            if (a.Contains("--no-arrow-flow")) NoteSwingPlanner.ArrowFlow = false;   // debug: 箭頭照正方向揮 (舊版)
            { var af = opt(a, "--arrow-flow-scale", null); if (af != null) NoteSwingPlanner.ArrowFlowScale = float.Parse(af, System.Globalization.CultureInfo.InvariantCulture); }
            if (a.Contains("--no-sway")) MotionGenerator.UseSway = false;       // debug: 不用模型學到的頭部晃動 (用內建的小晃動)
            if (a.Contains("--jitter")) MotionGenerator.UseJitter = true;   // debug: 加模型學到的手部細小抖動 (預設不加)
            { var cp = opt(a, "--cut-spread", null); if (cp != null) NoteSwingPlanner.CutSpread = float.Parse(cp, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 每一刀的時機 / 歪多少分散到幾倍 (1 = 照真人)
            { var jh = opt(a, "--jitter-hit", null); if (jh != null) { var p = jh.Split(','); MotionGenerator.JitterHitClear = float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture); MotionGenerator.JitterHitFade = float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture); } }   // debug: 命中前後不抖的範圍 (秒)
            { var jg = opt(a, "--jitter-gain", null); if (jg != null) MotionGenerator.JitterRotGain = float.Parse(jg, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 轉動抖動校正倍率
            if (a.Contains("--no-game-bomb")) GameRules.BombCheck = false;   // debug: 不做遊戲判定的炸彈檢查
            if (a.Contains("--no-bomb-walls")) GameRules.BombWalls = false;   // debug: 整排炸彈不當成牆
            if (a.Contains("--no-game-notes")) GameRules.NoteCheck = false;   // debug: 不做遊戲判定的方塊檢查 / 重新生成
            { var rp = opt(a, "--repair-passes", null); if (rp != null) MotionGenerator.RepairPasses = int.Parse(rp); }   // debug
            { var gb = opt(a, "--game-bomb-target", null); if (gb != null) GameRules.BombTarget = float.Parse(gb, System.Globalization.CultureInfo.InvariantCulture); }   // debug
            if (a.Contains("--bomb-model-safety")) BombAvoider.SafetyFromModel = true;   // debug: 舊版
            { var ds = opt(a, "--dot-bomb-safety", null); if (ds != null) BombAvoider.DotBombSafety = float.Parse(ds, System.Globalization.CultureInfo.InvariantCulture); }   // debug
            { var bs = opt(a, "--bomb-clear-soft", null); if (bs != null) MotionGenerator.BombClearSoft = float.Parse(bs, System.Globalization.CultureInfo.InvariantCulture); }   // debug   // debug: 快速來回揮不放大幅度 (舊版)
            if (a.Contains("--no-pace")) SwingTemplates.PaceByNjs = false;   // debug: 不按 NJS 調整揮刀節奏 (舊版)
            string mtw = opt(a, "--max-twist", null); if (mtw != null) PoseCalculator.MaxTwistInWindow = float.Parse(mtw, System.Globalization.CultureInfo.InvariantCulture);   // debug: 0.6 秒內最多扭轉 (大數字 = 舊版)
            string hcs = opt(a, "--head-soft", null); if (hcs != null) MotionGenerator.HeadClearSoft = float.Parse(hcs, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string ec = opt(a, "--eye-clear", null); if (ec != null) MotionGenerator.EyeClear = float.Parse(ec, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string bsw = opt(a, "--bomb-sway", null); if (bsw != null) PoseCalculator.BombSway = float.Parse(bsw, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string bcl = opt(a, "--bomb-clear", null); if (bcl != null) MotionGenerator.BombClear = float.Parse(bcl, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string dlp = opt(a, "--dot-layer", null); if (dlp != null) NoteSwingPlanner.DotLayerPref = float.Parse(dlp, System.Globalization.CultureInfo.InvariantCulture);   // debug
            if (Array.IndexOf(a, "--no-dot-flow") >= 0) NoteSwingPlanner.DotFlow = false;   // debug: 點塊只切正上下
            string dfs = opt(a, "--dot-flow-scale", null); if (dfs != null) NoteSwingPlanner.DotFlowScale = float.Parse(dfs, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string knee = opt(a, "--amp-knee", null);   // debug: 揮動幅度壓縮的起點 (度)
            if (knee != null) SwingTemplates.AmplitudeKnee = float.Parse(knee, System.Globalization.CultureInfo.InvariantCulture);
            string bd = opt(a, "--blend-delay", null);   // debug
            if (bd != null) NoteSwingPlanner.BlendDelay = float.Parse(bd, System.Globalization.CultureInfo.InvariantCulture);
            if (Array.IndexOf(a, "--bomb-up") >= 0) BombAvoider.PreferUp = true;   // debug
            string span = opt(a, "--bomb-span", null);   // debug: 一串炸彈最長跨度 (秒)
            if (span != null) BombAvoider.MaxClusterSpan = float.Parse(span, System.Globalization.CultureInfo.InvariantCulture);
            string pfr = opt(a, "--push-far", null); if (pfr != null) MotionGenerator.PushFarRate = float.Parse(pfr, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string ptr = opt(a, "--push-turn", null); if (ptr != null) MotionGenerator.PushTurnRate = float.Parse(ptr, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string lg = opt(a, "--legacy", null); if (lg != null) NoteSwingPlanner.Legacy = int.Parse(lg);   // debug
            string lsr = opt(a, "--limit-side-rate", null); if (lsr != null) HumanModel.LimitSideTurnRate = float.Parse(lsr, System.Globalization.CultureInfo.InvariantCulture);   // debug
            if (Array.IndexOf(a, "--no-cut-habits") >= 0) NoteSwingPlanner.CutHabits = false;   // debug: 方塊時間命中、瞄準中心 (舊版)
            string ssa = opt(a, "--strip-amp", null); if (ssa != null) NoteSwingPlanner.StripSwingAmp = float.Parse(ssa, System.Globalization.CultureInfo.InvariantCulture);   // debug
            string dk = opt(a, "--debug-keys", null);   // debug: "起,迄" 秒, 印出這段的關鍵幀指向
            if (dk != null) { var p = dk.Split(','); NoteSwingPlanner.DebugKeysFrom = float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture); NoteSwingPlanner.DebugKeysTo = float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture); }
            NoteSwingPlanner.DebugDots =Array.IndexOf(a, "--debug-dots") >= 0;
            string dbc = opt(a, "--dot-bomb-cost", null);   // debug: 點塊方向規劃裡炸彈的代價 (0 = 不看炸彈)
            if (dbc != null) NoteSwingPlanner.DotBombCost = float.Parse(dbc, System.Globalization.CultureInfo.InvariantCulture);
            string upm = opt(a, "--up-margin", null);
            if (upm != null) BombAvoider.UpMargin = float.Parse(upm, System.Globalization.CultureInfo.InvariantCulture);
            string safety = opt(a, "--bomb-safety", null);   // debug: 炸彈安全餘量 (米)
            if (safety != null) BombAvoider.Safety = float.Parse(safety, System.Globalization.CultureInfo.InvariantCulture);
            string rsm = opt(a, "--roll-smooth", null); if (rsm != null) PoseCalculator.RollOffsetSmoothSigma = float.Parse(rsm, System.Globalization.CultureInfo.InvariantCulture);   // debug: 反手扭轉偏移的平滑 (秒)
            string armSmooth = opt(a, "--arm-smooth", null);   // debug: 手臂跟隨指向的平滑 (秒)
            if (armSmooth != null) PoseCalculator.ArmSmoothSigma = float.Parse(armSmooth, System.Globalization.CultureInfo.InvariantCulture);

            if (a.Contains("--no-center")) CutRefiner.Center = false;   // debug: 不把切面拉到方塊中心
            if (a.Contains("--no-extend")) CutRefiner.Swings = false;   // debug: 前後揮不夠時不拉遠折返點
            { var cg = opt(a, "--chain-gap", null); if (cg != null) NoteSwingPlanner.ChainGap = float.Parse(cg, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 同方向兩刀併成一刀的最長間隔 (秒)
            { var sr = opt(a, "--sweep", null); if (sr != null) NoteSwingPlanner.SweepRate = float.Parse(sr, System.Globalization.CultureInfo.InvariantCulture); }   // debug: 一刀好幾塊的掃劍速度 (度/秒)

            LoadModel(modelPath);
            if (Array.IndexOf(a, "--no-arm") >= 0) ModelManager.Current.arm = null;   // debug: 不用手臂模板
            string folder = MapLoader.FindFolder(gameDir, mapArg);
            var map = MapLoader.Load(folder, difficulty, opt(a, "--mode", "Standard"));
            foreach (var w in map.warnings) Console.WriteLine("[warn] " + w);
            string hash = Directory.Exists(mapArg) ? map.hash : mapArg.ToUpperInvariant();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var notes = map.notes;
            var bombs = map.bombs;
            if (leftHanded)
            {
                notes = notes.Select(n => { var c = n.CopyWith(); c.Mirror(4); if (BotPlayMath.NoteCoords.TryGetValue(n, out var p)) BotPlayMath.NoteCoords[c] = new Vector2(-p.x - 1f, p.y); return c; }).ToList();
                bombs = bombs.Select(n => { var c = n.CopyWith(); c.Mirror(4); return c; }).ToList();
            }
            var allNotes = notes.Where(n => n.scoringType != NoteData.ScoringType.Ignore && n.gameplayType != NoteData.GameplayType.Bomb &&
                                            (n.colorType == ColorType.ColorA || n.colorType == ColorType.ColorB)).ToList();
            string orderFrom = opt(a, "--order-from", null);
            if (orderFrom != null)
            {
                // debug: 照另一份回放 (例如遊戲內生成的) 的方塊事件順序排列, 用來排查順序造成的差異
                var ev = BsorReader.Read(orderFrom).notes;
                var pool = allNotes.ToList(); var ordered = new List<NoteData>();
                foreach (var e in ev)
                {
                    int k = pool.FindIndex(n => Math.Abs(n.time - e.time) < 1e-3f && MotionGenerator.NoteId(n, noArrows) == e.id);
                    if (k >= 0) { ordered.Add(pool[k]); pool.RemoveAt(k); }
                }
                ordered.AddRange(pool);
                allNotes = ordered;
            }
            string jitter = opt(a, "--jitter", null);
            if (jitter != null)
            {
                // debug: 給方塊時間加極小的擾動, 找出對數值誤差敏感的地方
                var rnd = new Random(int.Parse(jitter));
                foreach (var n in allNotes) n.time += (float)(rnd.NextDouble() - 0.5) * 2e-5f;
            }
            float rt = MotionGenerator.ReactionTime(map.njs, map.bpm, map.offset, out float jd);
            var motion = MotionGenerator.Generate(allNotes, bombs, map.obstacles, map.njs, rt, leftHanded, noArrows);

            // 每刀的切擊資料照生成的軌跡算 (和遊戲內 BotPlayGenerator 一樣); --perfect = 舊版全部 115
            var cuts = Array.IndexOf(a, "--perfect") >= 0 ? new Dictionary<NoteData, CutScorer.Cut>() : CutScorer.Score(motion);
            int score = 0, combo = 0, maxScore = 0;
            foreach (var n in allNotes)
            {
                combo++;
                int mult = combo >= 14 ? 8 : combo >= 6 ? 4 : combo >= 2 ? 2 : 1;
                int max = MotionGenerator.MaxCutScore(n.scoringType);
                score += (cuts.TryGetValue(n, out var c) ? c.cutScore : max) * mult;
                maxScore += max * mult;
            }

            // No Fail: 伺服器會照揮刀重算, 本機算不出的失誤在極密的段落會連續出現, 血條歸零就變成失敗紀錄 (不上主頁、Discord 沒預覽圖).
            // auto: 最密的 1 秒超過 NoFailAutoNps 顆方塊就開 (♿Nuclear Star 那種整人譜). 開了分數 x0.5
            float peak = PeakNotesPerSecond(allNotes);
            string nfOpt = (opt(a, "--nf", "auto") ?? "auto").ToLowerInvariant();
            float nfAt = NoFailAutoNps; string nfa = opt(a, "--nf-auto-nps", null); if (nfa != null) nfAt = float.Parse(nfa, System.Globalization.CultureInfo.InvariantCulture);
            bool noFail = nfOpt == "on" || (nfOpt == "auto" && peak > nfAt);
            int modScore = noFail ? score / 2 : score;
            var mods = new List<string>(); if (noFail) mods.Add("NF"); if (noArrows) mods.Add("NA");

            using (var fs = File.Create(outPath))
            using (var w = new BinaryWriter(fs))
                WriteBsor(w, map, hash, difficulty, leftHanded, noArrows, string.Join(",", mods), modScore, allNotes, motion, cuts);

            Console.WriteLine($"{map.songName} [{difficulty}] v{map.formatVersion}  BPM {map.bpm}  NJS {map.njs}  offset {map.offset}  RT {rt * 1000f:F0} ms  JD {jd:F2}");
            Console.WriteLine($"方塊 {allNotes.Count}  炸彈 {bombs.Count}  牆 {map.obstacles.Count}  幀 {motion.count}  模型 {ModelManager.CurrentId}  身高 {BotPlayMath.PlayerHeight:F2}  ({sw.ElapsedMilliseconds} ms)");
            Console.WriteLine($"分數 {score} / {maxScore} ({100.0 * score / Math.Max(1, maxScore):F2}%)");
            int simMiss = motion.sim?.Count(s => s.res == GameRules.CutResult.Miss) ?? 0, simBad = motion.sim?.Count(s => s.res == GameRules.CutResult.Bad) ?? 0;
            if (simMiss + simBad > 0) Console.WriteLine($"預測失誤: 漏 {simMiss}  切錯 {simBad} (照遊戲判定模擬; 上面的分數沒有扣, 伺服器會扣)");
            Console.WriteLine($"最密 1 秒 {peak:F0} 顆" + (noFail ? $"  -> 開 No Fail{(nfOpt == "auto" ? $" (自動: 超過 {nfAt:F0} 顆)" : "")}, 分數 x0.5 = {modScore}" : ""));
            Console.WriteLine($"已寫入 {outPath}");
            return 0;
        }

        static void LoadModel(string path)
        {
            if (Directory.Exists(path)) path = Path.Combine(path, "model.json");
            string json; ModelTrust trust;
            if (path.EndsWith(ApModelFile.Extension, StringComparison.OrdinalIgnoreCase)) json = ApModelFile.Unpack(File.ReadAllBytes(path), out trust);
            else { json = File.ReadAllText(path); trust = ModelTrust.Unpacked; }
            var m = JsonConvert.DeserializeObject<BotPlayModel>(json);
            string err = m == null ? "模型文件是空的" : m.Validate();
            if (err != null) throw new InvalidDataException(err);
            ModelManager.Current = m;
            ModelManager.CurrentTrust = trust;
            ModelManager.CurrentFingerprint = ApModelFile.Fingerprint(json);
            string name = Path.GetFileName(path) == "model.json" ? Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) + "/" : Path.GetFileName(path);
            ModelManager.CurrentId = name;
        }

        // ---------------- .bsor (和 BeatLeader ReplayEncoder 同一個格式) ----------------
        static void Str(BinaryWriter w, string s) { var b = Encoding.UTF8.GetBytes(s ?? ""); w.Write(b.Length); w.Write(b); }
        static void V(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        static void Q(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }

        /// <summary>自動開 No Fail 的門檻: 譜面最密的 1 秒超過這麼多顆方塊</summary>
        public static float NoFailAutoNps = 100f;   // 43C003 E+ 最密 66 顆: 沒開也打完 (82 次失誤); ♿Nuclear Star Easy 324 顆: 226 秒血條歸零

        static float PeakNotesPerSecond(List<NoteData> notes)
        {
            var t = notes.Select(n => n.time).OrderBy(x => x).ToList();
            int best = 0;
            for (int i = 0, j = 0; i < t.Count; i++) { while (t[i] - t[j] >= 1f) j++; best = Math.Max(best, i - j + 1); }
            return best;
        }

        static void WriteBsor(BinaryWriter w, LoadedMap map, string hash, string difficulty, bool leftHanded, bool noArrows, string modifiers,
                              int score, List<NoteData> notes, MotionFrames m, Dictionary<NoteData, CutScorer.Cut> cuts)
        {
            w.Write(0x442d3d69);
            w.Write((byte)1);

            w.Write((byte)0);   // info
            // 模組版本號: BeatLeader 伺服器要求第二段 >= 3 (和 BotPlayGenerator 一致)
            Str(w, "0.10.666"); Str(w, "1.40.8"); Str(w, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            Str(w, "Bot Play"); Str(w, "Bot Play"); Str(w, MotionGenerator.Platform);
            Str(w, MotionGenerator.TrackingSystem); Str(w, MotionGenerator.Hmd); Str(w, MotionGenerator.Controller);
            Str(w, hash); Str(w, map.songName); Str(w, map.mapper); Str(w, difficulty);
            w.Write(score);
            Str(w, map.characteristic); Str(w, "DefaultEnvironment"); Str(w, modifiers);
            w.Write(0f); w.Write(leftHanded); w.Write(BotPlayMath.PlayerHeight);
            w.Write(0f); w.Write(0f); w.Write(0f);

            w.Write((byte)1);   // frames
            w.Write((uint)m.count);
            for (int i = 0; i < m.count; i++)
            {
                w.Write(m.t0 + i * m.dt); w.Write((int)Math.Round(1f / m.dt));
                V(w, m.headPos[i]); Q(w, m.headRot[i]);
                V(w, m.leftPos[i]); Q(w, m.leftRot[i]);
                V(w, m.rightPos[i]); Q(w, m.rightRot[i]);
            }

            w.Write((byte)2);   // notes (切擊資料來自 CutScorer, 和遊戲內 NoteEventBuilder 一樣; 沒有的退回 115)
            w.Write((uint)notes.Count);
            foreach (var n in notes)
            {
                bool has = cuts.TryGetValue(n, out var c);
                w.Write(MotionGenerator.NoteId(n, noArrows)); w.Write(has ? n.time - c.timeDev : n.time); w.Write(n.time); w.Write(0);
                CutVectors(n.cutDirection, out var dir, out var normal);
                w.Write(true); w.Write(true); w.Write(true); w.Write(false);
                w.Write(IncorporateBool(has ? c.speed : 42f, true));
                V(w, has ? c.saberDir : dir);
                w.Write((int)n.colorType);
                w.Write(has ? c.timeDev : 0f); w.Write(has ? c.dirDev : 0f);
                V(w, has ? c.point : BotPlayMath.GetNotePos(n)); V(w, has ? c.normal : normal);
                w.Write(has ? c.dist : 0f); w.Write(has ? c.dirDev - 90f : 0f); w.Write(has ? c.before : 1f); w.Write(has ? c.after : 1f);
            }

            w.Write((byte)3); w.Write(0u);                                              // walls
            w.Write((byte)4); w.Write(1u); w.Write(BotPlayMath.PlayerHeight); w.Write(0f);  // heights
            w.Write((byte)5); w.Write(0u);                                              // pauses
            w.Write((byte)6);                                                           // saber offsets
            for (int k = 0; k < 2; k++) { V(w, Vector3.zero); Q(w, new Quaternion(0f, 0f, 0f, 0f)); }
            w.Write((byte)7);                                                           // custom data: 浮水印
            var mark = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
            {
                generator = "BS-BotPlay-Humanized (standalone)",
                version = Plugin.Version,
                model = ModelManager.CurrentId,
                modelName = ModelManager.Current?.meta?.name,
                modelFingerprint = ModelManager.CurrentFingerprint,
                modelTrust = ModelManager.CurrentTrust.ToString(),
                generatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            }));
            w.Write(1); Str(w, "BotPlay"); w.Write(mark.Length); w.Write(mark);
        }

        static float IncorporateBool(float v, bool flag)
        {
            int i = BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
            i = flag ? i | 1 : i & ~1;
            return BitConverter.ToSingle(BitConverter.GetBytes(i), 0);
        }

        static void CutVectors(NoteCutDirection d, out Vector3 dir, out Vector3 normal)
        {
            const float s = 0.7071f;
            switch (d)
            {
                case NoteCutDirection.Up: dir = Vector3.up; normal = Vector3.left; break;
                case NoteCutDirection.Left: dir = Vector3.left; normal = Vector3.up; break;
                case NoteCutDirection.Right: dir = Vector3.right; normal = Vector3.down; break;
                case NoteCutDirection.UpLeft: dir = new Vector3(-s, s, 0f); normal = new Vector3(s, s, 0f); break;
                case NoteCutDirection.UpRight: dir = new Vector3(s, s, 0f); normal = new Vector3(s, -s, 0f); break;
                case NoteCutDirection.DownLeft: dir = new Vector3(-s, -s, 0f); normal = new Vector3(-s, s, 0f); break;
                case NoteCutDirection.DownRight: dir = new Vector3(s, -s, 0f); normal = new Vector3(-s, -s, 0f); break;
                default: dir = Vector3.down; normal = Vector3.right; break;
            }
        }
    }
}
