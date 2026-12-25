using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace BotPlay.Core
{
    public sealed class TrainOptions
    {
        public SelectionOptions selection = new SelectionOptions();
        public int minReplays = 10;          // 少於這個數就不訓練
        public string modelName = "my-model";
        public string author = "";
        public StarService stars;            // null = 不查星數
        public bool network = true;          // 允許連網查星數
        public string modVersion = "";
        public string mode = "manual";       // manual / auto
        public int rollingDays;              // auto 模式的滾動天數
        public Action<string> progress;
        public CancellationToken cancel;
        public string gameDir;               // 讀譜面 (學躲牆 / 躲炸彈); null = 從 replay 資料夾往上推
    }

    /// <summary>
    /// 從本機 BeatLeader replay 訓練 BotPlay 模型. 演演算法和 tools/ 下的 Python 指令碼一致:
    ///   wrist_fit.py (手的位置/扭轉/限位), tech_templates.py (按轉向角度分組的揮刀模板), roll_offset_templates.py (反手扭轉)
    /// 純 C#, 不依賴 Unity, 可以在後臺執行緒跑.
    /// </summary>
    public static partial class ModelTrainer
    {
        /// <summary>
        /// 訓練器版本. 訓練出來的模型內容有變 (多了 / 改了學到的東西) 就加 1, 只改介面或篩選選項不用加.
        ///   v1  手的位置 / 扭轉 / 限位, 按轉向分組的揮刀模板, 反手扭轉
        ///   v2  記錄玩家身高 (身高感知)
        ///   v3  手臂位置模板, 揮刀模板改成對齊峰值
        ///   v4  個人習慣 style (點塊角度, 側閃, 下蹲, 炸彈間距); 不再用惡搞譜訓練
        ///   v5  切擊習慣 style.cuts (切的時候方塊的深度 = 提早多少切, 切面偏離方塊中心多少); 生成的分數改成照軌跡算
        ///   v6  頭部晃動 style.sway (跟著揮刀晃 + 自己的小晃動), 手部細小抖動 style.jitter
        ///   v7  箭頭轉向 style.arrows (轉向時實際揮的方向往少轉的那邊歪多少)
        ///   v8  揮刀模板: 收勢照 "和下一刀的關係" 分組 (原本照上一刀, 轉向的收勢會學到來回揮的大收勢), 加 8 個方向的細分組 (折返時往哪一側繞弧),
        ///       轉向時每一刀之間的自然變化 (alphaVar / betaVar), 來回揮的折返軌跡樣本 (turns)
        /// 舊模型 meta.trainer 是 "AutoPlay-trainer/1" (改名前, 對應 v1~v4 都有可能, 看有沒有 style / arm 區塊).
        /// </summary>
        public const int TrainerRevision = 8;
        public const string TrainerVersion = "BotPlay-trainer v8";

        // ---- 和 Python 版一致的常量 ----
        const double MergeGap = 0.06;                                    // 0.06s 內的切塊算同一刀
        static readonly double[] GapBins = { 0.10, 0.18, 0.26, 0.36, 0.50, 0.75, 1.20, 3.0 };
        static readonly double[] RelEdges = { 30, 67.5, 112.5, 157.5 };
        const double TauStart = -0.70, TauStepFine = 0.01; const int TauFine = 111;   // -0.70..0.40, 輸出隔一個取 -> 56
        const double RollTauStart = -0.20, RollTauStep = 0.02; const int RollTau = 21;

        // rel / gap: 和上一刀的夾角分組 / 間隔 (預揮用); relNext / gapNext: 和下一刀的 (收勢用). sector: 揮動方向 8 等分 (0=→ 2=↑ 4=← 6=↓, 左手鏡像成右手)
        sealed class Row { public int rel, relNext, dir, sector; public double gap, gapNext; public float[] alpha, beta; }

        public static BotPlayModel Train(TrainOptions o, out string report)
        {
            var log = new System.Text.StringBuilder();
            void P(string s) { log.AppendLine(s); o.progress?.Invoke(s); }

            P("掃描回放…");
            var sel = ReplaySelector.Select(o.selection, o.stars, o.network, P, o.cancel);
            P(sel.Summary());
            var files = sel.picked.Select(e => e.path).ToList();
            var entryOf = sel.picked.ToDictionary(e => e.path);
            if (files.Count < o.minReplays)
                throw new InvalidOperationException($"符合條件的 replay 只有 {files.Count} 份, 至少需要 {o.minReplays} 份 (可以放寬日期範圍)");

            // ---------- 第 1 輪: 手部模型 + 揮刀模板 ----------
            var hand = new HandAcc[] { new HandAcc(), new HandAcc() };
            var rows = new List<Row>();
            var turnRows = new List<TurnRow>();
            var used = new List<string>();
            var style = new StyleAcc(o.gameDir ?? GameDirFrom(o.selection?.replaysDir));
            var motion = new MotionNoiseAcc();
            var npsList = new List<double>();
            var headList = new List<double>();
            int done = 0;
            foreach (var f in files)
            {
                o.cancel.ThrowIfCancellationRequested();
                P($"[1/2] 分析 {++done}/{files.Count}: {Path.GetFileName(f)}");
                BsorReplay rep;
                try { rep = BsorReader.Read(f); } catch (Exception ex) { P($"   跳過 (讀取失敗: {ex.Message})"); continue; }
                double nps = Nps(rep);
                if (nps < MinNps) { P($"   跳過 (太簡單: {nps:F1} NPS)"); continue; }
                var fr = Prepare(rep);
                if (fr == null) continue;
                AccumulateHands(fr, rep, hand);
                try { style.Add(fr, rep); } catch (Exception ex) { P($"   個人習慣統計失敗: {ex.Message}"); }
                try { motion.Add(fr, rep); } catch (Exception ex) { P($"   晃動統計失敗: {ex.Message}"); }
                CollectSwings(fr, rep, rows, turnRows);
                used.Add(f);
                npsList.Add(nps);
                headList.Add(MedianHeadY(fr));
            }
            files = used;
            if (files.Count < o.minReplays)
                throw new InvalidOperationException($"可用的 replay 只有 {files.Count} 份, 至少需要 {o.minReplays} 份");

            var model = new BotPlayModel();
            model.left = hand[0].Solve();
            model.right = hand[1].Solve();
            int minCount = Math.Max(30, Math.Min(80, rows.Count / 500));
            model.templates = BuildTemplates(rows, minCount);
            model.templates.turns = BuildTurns(turnRows, P);
            P($"挥刀样本 {rows.Count} 次, 模板 {model.templates.groups.Count} 组 (每组至少 {minCount} 次)");

            // ---------- 第 2 輪: 反手扭轉偏移 (要用到剛訓練好的扭轉模型) ----------
            motion.SolveKernel();
            var roll = new RollAcc();
            var armRows = new List<ArmRow>();
            done = 0;
            foreach (var f in files)
            {
                o.cancel.ThrowIfCancellationRequested();
                P($"[2/2] 反手扭转 {++done}/{files.Count}");
                BsorReplay rep;
                try { rep = BsorReader.Read(f); } catch { continue; }
                var fr = Prepare(rep);
                if (fr == null) continue;
                roll.Accumulate(fr, rep, model);
                CollectArm(fr, rep, model, armRows);
                try { motion.AddResidual(fr, rep); } catch (Exception ex) { P($"   晃動統計失敗: {ex.Message}"); }
            }
            model.rollOffsets = roll.Solve();
            model.arm = BuildArm(armRows);
            model.style = style.Solve(P);
            var (sway, jitter) = motion.Solve(P);
            if (sway != null || jitter != null)
            {
                model.style = model.style ?? new StyleParams();
                model.style.sway = sway; model.style.jitter = jitter;
            }
            P($"手臂樣本 {armRows.Count} 次, 模板 {model.arm.groups.Count} 組");
            var hset = files.Select(f => (double)entryOf[f].info.height).Where(h => h > 1 && h < 2.5).ToList();
            if (hset.Count > 0 && headList.Count > 0)
                model.body = new BodyParams
                {
                    height = (float)Pct(hset, 0.5), heightMin = (float)hset.Min(), heightMax = (float)hset.Max(),
                    headHeight = (float)Pct(headList, 0.5),
                };

            model.meta = new ModelMeta
            {
                name = o.modelName,
                author = o.author ?? "",
                createdUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                trainer = TrainerVersion,
                replayCount = files.Count,
                swingCount = rows.Count,
                training = BuildInfo(o, sel, files.Select(f => entryOf[f]).ToList(), npsList, rows, P),
            };
            string err = model.Validate();
            if (err != null) throw new InvalidOperationException("訓練結果不完整: " + err);
            P($"完成: {files.Count} 份 replay, {rows.Count} 次挥刀");
            report = log.ToString();
            return model;
        }

        const double MinNps = 1.5;   // 平均每秒音符數低於這個的回放太簡單, 揮刀不像平常

        static double MedianHeadY(Frames fr)
        {
            var ys = new List<double>(fr.headPos.Length / 4 + 1);
            for (int k = 0; k < fr.headPos.Length; k += 4) ys.Add(fr.headPos[k].y);
            return Pct(ys, 0.5);
        }

        static double Nps(BsorReplay rep)
        {
            float t0 = float.MaxValue, t1 = float.MinValue; int n = 0;
            foreach (var x in rep.notes) if (x.type != 3) { n++; if (x.time < t0) t0 = x.time; if (x.time > t1) t1 = x.time; }
            return n < 2 || t1 <= t0 ? 0 : n / (t1 - t0);
        }

        // =====================================================================
        //  模型資訊: 訓練資料的統計 (不含玩家 ID)
        // =====================================================================
        static TrainingInfo BuildInfo(TrainOptions o, SelectionResult sel, List<ReplayEntry> used, List<double> nps, List<Row> rows, Action<string> P)
        {
            var so = o.selection;
            string Most(IEnumerable<string> xs) => xs.Where(x => !string.IsNullOrEmpty(x)).GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";
            string All(IEnumerable<string> xs) => string.Join(", ", xs.Where(x => !string.IsNullOrEmpty(x)).GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(4));
            var ti = new TrainingInfo
            {
                modVersion = o.modVersion ?? "",
                playerName = Most(used.Select(e => e.info.playerName)),
                platform = Most(used.Select(e => e.info.platform)),
                hmd = CleanHmd(Most(used.Select(e => e.info.hmd))),
                gameVersions = All(used.Select(e => e.info.gameVersion)),
                beatLeaderVersions = All(used.Select(e => e.info.modVersion)),
                mode = o.mode ?? "manual",
                rollingDays = o.rollingDays,
                rangeFrom = so.fromUtc?.ToString("yyyy-MM-dd") ?? "",
                rangeTo = so.toUtc?.ToString("yyyy-MM-dd") ?? "",
                perMapCap = so.perMapCap,
                maxReplays = so.maxReplays,
                minStars = so.minStars,
                rankedOnly = so.rankedOnly,
                preferAcc = so.preferAcc,
                selection = sel.Summary(),
                dataFrom = used.Count > 0 ? used.Min(e => e.timeUtc).ToString("yyyy-MM-dd") : "",
                dataTo = used.Count > 0 ? used.Max(e => e.timeUtc).ToString("yyyy-MM-dd") : "",
                uniqueMaps = used.Select(e => (e.info.hash ?? "").ToUpperInvariant()).Distinct().Count(),
                npsMedian = (float)Pct(nps, 0.5),
                npsP90 = (float)Pct(nps, 0.9),
                techShare = rows.Count > 0 ? rows.Count(r => r.rel <= 2) / (float)rows.Count : 0f,   // 和上一刀轉向 <= 90 度
            };

            if (o.stars != null)
            {
                int k = 0;
                foreach (var e in used)
                {
                    o.cancel.ThrowIfCancellationRequested();
                    if (e.stars == null || !e.stars.blChecked || !e.stars.ssChecked)
                        e.stars = o.stars.Get(e.info.hash, e.info.difficulty, o.network, o.cancel);
                    if (++k % 10 == 0) P($"查詢星數 {k}/{used.Count}" + (o.stars.Offline ? " (離線, 只用快取)" : ""));
                }
                o.stars.Save();
                var st = used.Select(e => e.stars).Where(x => x != null).ToList();
                ti.blStars = Stats(st.Select(x => x.blStars));
                ti.blTech = Stats(st.Select(x => x.blTech));
                ti.blPass = Stats(st.Select(x => x.blPass));
                ti.blAcc = Stats(st.Select(x => x.blAcc));
                var ss = st.Where(x => x.ssRanked && x.ssStars != null).Select(x => (double)x.ssStars.Value).ToList();
                ti.ssRankedCount = ss.Count;
                ti.ssStarsMedian = (float)Pct(ss, 0.5);
            }
            return ti;
        }

        // BL 的 hmd 欄位有時是 ""Oculus""""Oculus Quest2"" 這種拼接, 取最後一段
        static string CleanHmd(string h)
        {
            if (string.IsNullOrEmpty(h)) return "";
            var parts = h.Split('"');
            for (int i = parts.Length - 1; i >= 0; i--) if (parts[i].Trim().Length > 0) return parts[i].Trim();
            return h;
        }

        static StarStats Stats(IEnumerable<float?> xs)
        {
            var v = xs.Where(x => x != null && x > 0).Select(x => (double)x.Value).ToList();
            if (v.Count == 0) return null;
            return new StarStats { count = v.Count, median = (float)Pct(v, 0.5), p10 = (float)Pct(v, 0.1), p90 = (float)Pct(v, 0.9) };
        }

        static double Pct(List<double> v, double q)
        {
            if (v.Count == 0) return 0;
            var s = v.OrderBy(x => x).ToList();
            double pos = q * (s.Count - 1); int i = (int)Math.Floor(pos);
            return i + 1 < s.Count ? s[i] + (s[i + 1] - s[i]) * (pos - i) : s[i];
        }

        // =====================================================================
        //  幀預處理: 去掉時間不遞增的幀, 按頭的平均朝向把房間偏航轉正
        // =====================================================================
        sealed class Frames
        {
            public double[] t;
            public V3[] headPos;
            public V3[][] pos = new V3[2][];
            public Q4[][] rot = new Q4[2][];
            public V3[][] fwd = new V3[2][];
            public Q4[] headRot;
        }

        static Frames Prepare(BsorReplay rep)
        {
            int n = rep.time?.Length ?? 0;
            if (n < 100) return null;
            var keep = new List<int>(n) { 0 };
            for (int i = 1; i < n; i++) if (rep.time[i] > rep.time[i - 1]) keep.Add(i);
            int m = keep.Count;

            double sx = 0, sz = 0;
            foreach (int i in keep) { var hf = Q4.From(rep.head[i]).Rotate(V3.Z); sx += hf.x; sz += hf.z; }
            double psi = Math.Atan2(sx / m, sz / m);
            double c = Math.Cos(-psi), s = Math.Sin(-psi);
            var yaw = new Q4(0, Math.Sin(-psi / 2), 0, Math.Cos(-psi / 2));
            V3 RY(V3 v) => new V3(c * v.x + s * v.z, v.y, -s * v.x + c * v.z);

            var fr = new Frames { t = new double[m], headPos = new V3[m], headRot = new Q4[m] };
            for (int h = 0; h < 2; h++) { fr.pos[h] = new V3[m]; fr.rot[h] = new Q4[m]; fr.fwd[h] = new V3[m]; }
            for (int k = 0; k < m; k++)
            {
                int i = keep[k];
                fr.t[k] = rep.time[i];
                fr.headPos[k] = RY(V3.From(rep.head[i]));
                fr.headRot[k] = (yaw * Q4.From(rep.head[i])).Normalized();
                for (int h = 0; h < 2; h++)
                {
                    float[] src = h == 0 ? rep.left[i] : rep.right[i];
                    fr.pos[h][k] = RY(V3.From(src));
                    var q = (yaw * Q4.From(src)).Normalized();
                    fr.rot[h][k] = q;
                    fr.fwd[h][k] = q.Rotate(V3.Z);
                }
            }
            return fr;
        }

        // =====================================================================
        //  手部模型 (wrist_fit.py): 位置 = b + A f 最小二乘; 扭轉 [cos,sin] = C feats(f); 限位 = 每個方位的 p99
        // =====================================================================
        sealed class HandAcc
        {
            readonly double[,] xtx = new double[4, 4];
            readonly double[,] xty = new double[4, 3];
            readonly double[,] ftf = new double[10, 10];
            readonly double[,] fty = new double[10, 2];
            readonly int[][] hist = Enumerable.Range(0, 12).Select(_ => new int[361]).ToArray();   // 方位 x 0.5° 角度
            public long count;

            public void Add(V3 f, V3 rel, double roll)
            {
                double[] x = { 1, f.x, f.y, f.z };
                double[] y = { rel.x, rel.y, rel.z };
                for (int a = 0; a < 4; a++) { for (int b = 0; b < 4; b++) xtx[a, b] += x[a] * x[b]; for (int b = 0; b < 3; b++) xty[a, b] += x[a] * y[b]; }
                double[] F = Feats(f);
                double cr = Math.Cos(roll), sr = Math.Sin(roll);
                for (int a = 0; a < 10; a++) { for (int b = 0; b < 10; b++) ftf[a, b] += F[a] * F[b]; fty[a, 0] += F[a] * cr; fty[a, 1] += F[a] * sr; }
                double ang = Math.Acos(Clamp(f.z, -1, 1)) * Rad2Deg;
                double az = Math.Atan2(f.y, f.x) * Rad2Deg;
                int bin = Math.Min(11, Math.Max(0, (int)Math.Floor((az + 180) / 30)));
                hist[bin][Math.Min(360, (int)(ang * 2))]++;
                count++;
            }

            public HandParams Solve()
            {
                var h = new HandParams();
                var W = SolveLS(xtx, xty, 4, 3);       // 4x3: 行0 = b, 行1..3 = A 的列
                for (int k = 0; k < 3; k++) h.b[k] = (float)W[0, k];
                for (int r = 0; r < 3; r++) for (int col = 0; col < 3; col++) h.A[r * 3 + col] = (float)W[1 + col, r];
                var C = SolveLS(ftf, fty, 10, 2);
                for (int k = 0; k < 10; k++) { h.rollCos[k] = (float)C[k, 0]; h.rollSin[k] = (float)C[k, 1]; }
                h.limitFirstCenter = -165f; h.limitStep = 30f;
                for (int b = 0; b < 12; b++)
                {
                    int tot = hist[b].Sum();
                    if (tot <= 100) { h.limitDeg[b] = 150f; continue; }
                    int acc = 0, target = (int)Math.Ceiling(tot * 0.99);
                    for (int k = 0; k <= 360; k++) { acc += hist[b][k]; if (acc >= target) { h.limitDeg[b] = k * 0.5f; break; } }
                }
                return h;
            }
        }

        static void AccumulateHands(Frames fr, BsorReplay rep, HandAcc[] hand)
        {
            double t0 = double.MaxValue, t1 = double.MinValue;
            foreach (var n in rep.notes) if (n.type == 0) { t0 = Math.Min(t0, n.time); t1 = Math.Max(t1, n.time); }
            if (t0 >= t1) return;
            for (int k = 0; k < fr.t.Length; k += 2)
            {
                if (fr.t[k] < t0 || fr.t[k] > t1) continue;
                for (int h = 0; h < 2; h++)
                {
                    V3 f = fr.fwd[h][k];
                    hand[h].Add(f, fr.pos[h][k] - fr.headPos[k], RollOf(fr.rot[h][k], f));
                }
            }
        }

        // =====================================================================
        //  揮刀模板 (tech_templates.py)
        // =====================================================================
        static void CollectSwings(Frames fr, BsorReplay rep, List<Row> rows, List<TurnRow> turns)
        {
            for (int h = 0; h < 2; h++)
            {
                var cuts = rep.notes.Where(n => n.type == 0 && n.saberType == h).OrderBy(n => n.time).ToList();
                if (cuts.Count < 20) continue;
                var sw = new List<double> { cuts[0].time };
                var one = new List<BsorNote> { cuts[0] }; var many = new List<bool> { false };   // 每一刀的第一顆; 是不是切了好幾顆
                foreach (var x in cuts.Skip(1)) if (x.time - sw[sw.Count - 1] > MergeGap) { sw.Add(x.time); one.Add(x); many.Add(false); } else many[many.Count - 1] = true;
                int m = sw.Count;
                var fc = new V3[m]; var d = new V3[m]; var nn = new V3[m];
                for (int i = 0; i < m; i++)
                {
                    fc[i] = Interp(fr, h, sw[i]);
                    var dd = (Interp(fr, h, sw[i] + 0.008) - Interp(fr, h, sw[i] - 0.008)).Normalized();
                    dd = (dd - fc[i] * V3.Dot(dd, fc[i])).Normalized();
                    d[i] = dd;
                    nn[i] = V3.Cross(fc[i], dd);
                }
                double sgn = h == 1 ? 1 : -1;
                for (int i = 0; i + 1 < m; i++)
                    if (!many[i] && !many[i + 1] && one[i].after >= 1f && one[i + 1].before >= 1f) AddTurn(fr, h, sw[i], sw[i + 1], fc[i], d[i], fc[i + 1], d[i + 1], turns);
                for (int i = 1; i < m - 1; i++)
                {
                    double g = sw[i] - sw[i - 1], gn = sw[i + 1] - sw[i];
                    if (g > 3.0 && gn > 3.0) continue;
                    var a = new double[TauFine];
                    var b = new double[TauFine];
                    for (int k = 0; k < TauFine; k++)
                    {
                        V3 F = Interp(fr, h, sw[i] + TauStart + k * TauStepFine);
                        a[k] = Math.Atan2(V3.Dot(F, d[i]), V3.Dot(F, fc[i]));
                        b[k] = Math.Asin(Clamp(V3.Dot(F, nn[i]), -1, 1)) * Rad2Deg * sgn;
                    }
                    Unwrap(a);
                    int i0 = (int)Math.Round(-TauStart / TauStepFine);
                    double shift = 2 * Math.PI * Math.Round(a[i0] / (2 * Math.PI));
                    var row = new Row { gap = g, gapNext = gn, alpha = new float[(TauFine + 1) / 2], beta = new float[(TauFine + 1) / 2] };
                    for (int k = 0, j = 0; k < TauFine; k += 2, j++) { row.alpha[j] = (float)((a[k] - shift) * Rad2Deg); row.beta[j] = (float)b[k]; }
                    row.rel = RelOf(d[i], d[i - 1]); row.relNext = RelOf(d[i + 1], d[i]);
                    row.dir = d[i].y < -0.5 ? 0 : d[i].y > 0.5 ? 1 : 2;
                    row.sector = ((int)Math.Round(Math.Atan2(d[i].y, d[i].x * sgn) / (Math.PI / 4)) + 8) % 8;
                    rows.Add(row);
                }
            }
        }

        // ---------------- 來回揮的折返軌跡樣本 ----------------
        const int TurnN = 17, TurnMax = 24, TurnMin = 8;
        sealed class TurnRow { public int sector; public double gap; public double[] x, y; }

        static void AddTurn(Frames fr, int h, double t0, double t1, V3 f0, V3 d0, V3 f1, V3 d1, List<TurnRow> turns)
        {
            double g = t1 - t0;
            if (g < GapBins[0] || g >= 1.2 || RelOf(d1, d0) != 4) return;
            V3 M(V3 v) => h == 1 ? v : new V3(-v.x, v.y, v.z);   // 左手鏡像成右手
            V3 fa = M(f0), da = M(d0), fb = M(f1), db = M(d1);
            V3 n = (V3.Cross(fa, da) - V3.Cross(fb, db)).Normalized(), c = fa + fb;
            c = (c - n * V3.Dot(c, n)).Normalized(); V3 e = V3.Cross(n, c);   // e: 第一刀揮的方向, n: 側向
            var x = new double[TurnN]; var y = new double[TurnN];
            for (int k = 0; k < TurnN; k++)
            {
                V3 F = M(Interp(fr, h, t0 + g * k / (TurnN - 1)));
                x[k] = Math.Atan2(V3.Dot(F, e), V3.Dot(F, c)); y[k] = Math.Asin(Clamp(V3.Dot(F, n), -1, 1)) * Rad2Deg;
            }
            Unwrap(x);
            for (int k = 0; k < TurnN; k++) x[k] *= Rad2Deg;
            double x0 = x[0], x1 = x[TurnN - 1], y0 = y[0], y1 = y[TurnN - 1];
            if (Math.Abs(x1 - x0) > 60 || Math.Abs(y1 - y0) > 60) return;
            for (int k = 0; k < TurnN; k++) { double u = k / (double)(TurnN - 1); x[k] -= x0 + (x1 - x0) * u; y[k] -= y0 + (y1 - y0) * u; }
            turns.Add(new TurnRow { sector = ((int)Math.Round(Math.Atan2(da.y, da.x) / (Math.PI / 4)) + 8) % 8, gap = g, x = x, y = y });
        }

        // 用頭尾都是 0 的前三個正弦諧波去配: 只剩平滑的弧, 突然的加減速都拿掉. rough = 配不上的部分 (度)
        static double[] Arc(double[] v, out double rough)
        {
            int n = v.Length - 1; var o = new double[n + 1];
            for (int h = 1; h <= 3; h++)
            {
                double a = 0; for (int k = 1; k < n; k++) a += v[k] * Math.Sin(Math.PI * h * k / n);
                a *= 2.0 / n; for (int k = 0; k <= n; k++) o[k] += a * Math.Sin(Math.PI * h * k / n);
            }
            double e = 0; for (int k = 0; k <= n; k++) e += (v[k] - o[k]) * (v[k] - o[k]);
            rough = Math.Sqrt(e / (n + 1)); return o;
        }

        static TurnSet BuildTurns(List<TurnRow> rows, Action<string> log)
        {
            var set = new TurnSet { samples = TurnN };
            for (int s = 0; s < 8; s++)
                for (int gi = 0; gi + 1 < GapBins.Length && GapBins[gi] < 1.2; gi++)
                {
                    var sel = rows.Where(r => r.sector == s && r.gap >= GapBins[gi] && r.gap < GapBins[gi + 1]).ToList();
                    if (sel.Count < 3 * TurnMin) continue;
                    double[] Mid(Func<TurnRow, double[]> f) => Enumerable.Range(0, TurnN).Select(k => MedianD(sel.Select(r => f(r)[k]).ToArray())).ToArray();
                    double[] mx = Mid(r => r.x), my = Mid(r => r.y);
                    // 只留平滑的弧 (Arc), 而且只用本來就平滑的那一半; 大小取中間的 (太大的多半是追蹤跳變 / 換手勢, 太小的沒有弧). 剩下的等距抽, 每次訓練結果一樣
                    var res = sel.Select(r => { var ax = Arc(r.x.Select((v, k) => v - mx[k]).ToArray(), out double qx); var ay = Arc(r.y.Select((v, k) => v - my[k]).ToArray(), out double qy); return (x: ax, y: ay, rough: qx + qy); }).ToList();
                    double Size((double[] x, double[] y, double rough) r) => Math.Sqrt(r.x.Sum(v => v * v) + r.y.Sum(v => v * v));
                    double Q(Func<(double[] x, double[] y, double rough), double> f, double p) => res.Select(f).OrderBy(v => v).ElementAt((int)(p * (res.Count - 1)));
                    double rough = Q(r => r.rough, 0.5), lo = Q(Size, 0.15), hi = Q(Size, 0.75);
                    res = res.Where(r => r.rough <= rough && Size(r) >= lo && Size(r) <= hi).ToList();
                    if (res.Count < TurnMin) continue;
                    int n = Math.Min(TurnMax, res.Count);
                    var pick = Enumerable.Range(0, n).Select(k => res[(int)((k + 0.5) * res.Count / n)]).ToList();
                    float[] R(double[] v) => v.Select(q => (float)Math.Round(q, 1)).ToArray();
                    set.groups.Add(new TurnGroup { sector = s, gap0 = (float)GapBins[gi], gap1 = (float)GapBins[gi + 1], along = pick.Select(r => R(r.x)).ToArray(), side = pick.Select(r => R(r.y)).ToArray() });
                }
            log?.Invoke($"來回揮的折返軌跡: {rows.Count} 次, 存 {set.groups.Sum(g => g.along.Length)} 筆 ({set.groups.Count} 組)");
            return set.groups.Count > 0 ? set : null;
        }

        static int RelOf(V3 a, V3 b)
        {
            double ang = Math.Acos(Clamp(V3.Dot(a, b), -1, 1)) * Rad2Deg; int r = 0;
            while (r < RelEdges.Length && ang >= RelEdges[r]) r++;
            return r;
        }

        const int MinFine = 40;   // 8 個方向的細分組至少要這麼多刀; 不夠的生成時退回 下 / 上 / 橫 的粗分組

        /// <summary>
        /// 一組模板的前半 (τ &lt; 0) 和後半 (τ &gt; 0) 分開統計: 前半用 "和上一刀的關係" 符合這一組的刀, 後半用 "和下一刀的關係" 符合的刀.
        /// 收勢要收多少、往哪一側繞, 取決於接下來要去哪裡, 不是從哪裡來.
        /// </summary>
        static TemplateSet BuildTemplates(List<Row> rows, int minCount)
        {
            var set = new TemplateSet { tauStart = (float)TauStart, tauStep = (float)(TauStepFine * 2), peakAligned = true, postByNext = true, fine = new List<SwingTemplateData>() };
            int i0 = (int)Math.Round(-TauStart / (TauStepFine * 2));
            for (int rel = 0; rel < 5; rel++)
                foreach (var (dir, fine) in Enumerable.Range(0, 4).Select(d => (d, false)).Concat(Enumerable.Range(0, 8).Select(d => (d, true))))
                    for (int gi = 0; gi + 1 < GapBins.Length; gi++)
                    {
                        double g0 = GapBins[gi], g1 = GapBins[gi + 1];
                        bool Dir(Row r) => fine ? r.sector == dir : dir == 3 || r.dir == dir;
                        var pre = rows.Where(r => r.rel == rel && r.gap >= g0 && r.gap < g1 && Dir(r)).ToList();
                        var post = rows.Where(r => r.relNext == rel && r.gapNext >= g0 && r.gapNext < g1 && Dir(r)).ToList();
                        int need = fine ? MinFine : minCount;
                        if (pre.Count < need || post.Count < need) continue;
                        int len = pre[0].alpha.Length;
                        var t = new SwingTemplateData { rel = rel, dir = dir, gap0 = (float)g0, gap1 = (float)g1, n = Math.Min(pre.Count, post.Count),
                                                        alpha = new float[len], beta = new float[len] };
                        if (rel < 4) { t.alphaVar = new float[len]; t.betaVar = new float[len]; }   // 來回揮的變化用折返軌跡樣本
                        // 太早 / 太晚的部分已經是上一刀之前 / 下一刀之後的動作, 變化量不看
                        int span = Math.Max(4, (int)Math.Round(0.95 * Math.Max(g0, 0.25 * (g0 + g1)) / (TauStepFine * 2)));
                        Half(AlignPeaks(pre, len), t, 0, i0, Math.Max(0, i0 - span), i0);
                        Half(AlignPeaks(post, len), t, i0 + 1, len - 1, i0, Math.Min(len - 1, i0 + span));
                        (fine ? set.fine : set.groups).Add(t);
                    }
            return set;
        }

        // 第 k0..k1 格的中位數曲線, 和這些刀之間主要的變化方式 (第一主成分 x 標準差, 只看 v0..v1 格): 一刀的曲線 ≈ 中位數 + z * var, z ~ N(0, 1)
        static void Half(List<Row> rows, SwingTemplateData t, int k0, int k1, int v0, int v1)
        {
            var buf = new float[rows.Count];
            foreach (bool side in new[] { false, true })
            {
                float[] C(Row r) => side ? r.beta : r.alpha;
                float[] mid = side ? t.beta : t.alpha, vr = side ? t.betaVar : t.alphaVar;
                for (int k = k0; k <= k1; k++)
                {
                    for (int j = 0; j < rows.Count; j++) buf[j] = C(rows[j])[k];
                    mid[k] = (float)Math.Round(Median(buf), 1);
                }
                if (vr == null) continue;
                int w = v1 - v0 + 1;
                var x = rows.Select(r => { var d = new double[w]; for (int k = 0; k < w; k++) d[k] = Clamp(C(r)[v0 + k] - mid[v0 + k], -40, 40); return d; }).ToList();
                // 離群的刀 (追蹤跳變 / 繞圈) 不算: 只用偏離量在 90% 以內的
                var norm = x.Select(d => d.Sum(q => q * q)).ToArray(); double cut = norm.OrderBy(q => q).ElementAt((int)(0.9 * (norm.Length - 1)));
                x = x.Where((d, j) => norm[j] <= cut).ToList();
                var u = new double[w]; for (int k = 0; k < w; k++) u[k] = 1;
                double lam = 0;
                for (int it = 0; it < 60; it++)
                {
                    var nu = new double[w];
                    foreach (var d in x) { double s = 0; for (int k = 0; k < w; k++) s += d[k] * u[k]; for (int k = 0; k < w; k++) nu[k] += s * d[k]; }
                    double l = Math.Sqrt(nu.Sum(q => q * q)); if (l < 1e-9) break;
                    lam = l / x.Count; for (int k = 0; k < w; k++) u[k] = nu[k] / l;
                }
                double sd = Math.Sqrt(Math.Max(0, lam)), sum = u.Sum();
                for (int k = 0; k < w; k++) { int q = v0 + k; if (q >= k0 && q <= k1) vr[q] = (float)Math.Round(u[k] * sd * (sum < 0 ? -1 : 1), 2); }
            }
        }

        /// <summary>
        /// 每次揮刀到達最遠點的時間不同, 直接在同一時間點取中位數會把高峰抹平
        /// (真人收勢各自最遠約 123°, 同時間點中位數只剩約 97°).
        /// 先把每條曲線的時間軸分段伸縮, 讓預揮最遠點 / 命中 / 後揮最遠點對齊到這組的中位時間, 再取中位數.
        /// </summary>
        static List<Row> AlignPeaks(List<Row> sel, int len)
        {
            double step = TauStepFine * 2;
            int i0 = (int)Math.Round(-TauStart / step);              // τ=0 的格子
            var ipre = new double[sel.Count]; var ipost = new double[sel.Count];
            for (int j = 0; j < sel.Count; j++)
            {
                var a = sel[j].alpha;
                int kMin = 0, kMax = i0 + 1;
                for (int k = 0; k < i0; k++) if (a[k] < a[kMin]) kMin = k;
                for (int k = i0 + 1; k < len; k++) if (a[k] > a[kMax]) kMax = k;
                ipre[j] = kMin; ipost[j] = kMax;
            }
            double Tpre = MedianD(ipre), Tpost = MedianD(ipost);
            // 太靠邊 (模板視窗裡沒有真正的最遠點) 就不伸縮那一段
            bool preOk = Tpre > 1 && Tpre < i0 - 1, postOk = Tpost > i0 + 1 && Tpost < len - 2;
            var res = new List<Row>(sel.Count);
            for (int j = 0; j < sel.Count; j++)
            {
                var r = sel[j];
                var na = new float[len]; var nb = new float[len];
                for (int k = 0; k < len; k++)
                {
                    double src = k;
                    if (k < i0 && preOk && ipre[j] > 0 && ipre[j] < i0)
                        src = k <= Tpre ? k * ipre[j] / Tpre : ipre[j] + (k - Tpre) * (i0 - ipre[j]) / (i0 - Tpre);
                    else if (k > i0 && postOk && ipost[j] > i0 && ipost[j] < len - 1)
                        src = k <= Tpost ? i0 + (k - i0) * (ipost[j] - i0) / (Tpost - i0) : ipost[j] + (k - Tpost) * (len - 1 - ipost[j]) / (len - 1 - Tpost);
                    na[k] = (float)Lerp(r.alpha, src); nb[k] = (float)Lerp(r.beta, src);
                }
                res.Add(new Row { rel = r.rel, relNext = r.relNext, dir = r.dir, sector = r.sector, gap = r.gap, gapNext = r.gapNext, alpha = na, beta = nb });
            }
            return res;
        }

        static double Lerp(float[] v, double x)
        {
            if (x <= 0) return v[0];
            if (x >= v.Length - 1) return v[v.Length - 1];
            int i = (int)Math.Floor(x); double w = x - i;
            return v[i] * (1 - w) + v[i + 1] * w;
        }

        static double MedianD(double[] v)
        {
            var c = (double[])v.Clone(); Array.Sort(c);
            int n = c.Length;
            return n % 2 == 1 ? c[n / 2] : 0.5 * (c[n / 2 - 1] + c[n / 2]);
        }

        // =====================================================================
        //  手臂位置模板: 真人手的位置 - 模型按指向推算的位置, 以切塊瞬間對齊, 換到揮刀座標系
        // =====================================================================
        const double ArmTauStart = -0.5, ArmTauStep = 0.02; const int ArmTau = 51;
        static readonly double[] ArmGapBins = { 0.0, 0.3, 0.6, 3.0 };
        sealed class ArmRow { public int dir; public double gap; public float[] along, side, fwd; }

        static V3 InterpV(double[] t, V3[] v, double tt)
        {
            if (tt <= t[0]) return v[0];
            if (tt >= t[t.Length - 1]) return v[t.Length - 1];
            int i = Array.BinarySearch(t, tt);
            if (i >= 0) return v[i];
            i = ~i;
            double w = (tt - t[i - 1]) / (t[i] - t[i - 1]);
            return v[i - 1] * (1 - w) + v[i] * w;
        }

        static void CollectArm(Frames fr, BsorReplay rep, BotPlayModel model, List<ArmRow> rows)
        {
            double t0 = fr.t[0], t1 = fr.t[fr.t.Length - 1];
            for (int h = 0; h < 2; h++)
            {
                var hp = model.Hand(h == 0);
                var cuts = rep.notes.Where(n => n.type == 0 && n.saberType == h).Select(n => (double)n.time).OrderBy(x => x).ToList();
                if (cuts.Count < 20) continue;
                var sw = new List<double> { cuts[0] };
                foreach (var x in cuts.Skip(1)) if (x - sw[sw.Count - 1] > MergeGap) sw.Add(x);
                double sgn = h == 1 ? 1 : -1;
                for (int i = 1; i < sw.Count - 1; i++)
                {
                    double gp = sw[i] - sw[i - 1], gn = sw[i + 1] - sw[i];
                    if (gp > 3.0 || gn > 3.0) continue;
                    if (sw[i] + ArmTauStart < t0 || sw[i] + ArmTauStart + (ArmTau - 1) * ArmTauStep > t1) continue;
                    V3 fc = Interp(fr, h, sw[i]);
                    V3 d = (Interp(fr, h, sw[i] + 0.008) - Interp(fr, h, sw[i] - 0.008)).Normalized();
                    d = (d - fc * V3.Dot(d, fc)).Normalized();
                    V3 n = V3.Cross(fc, d);
                    var row = new ArmRow { dir = d.y < -0.5 ? 0 : d.y > 0.5 ? 1 : 2, gap = Math.Min(gp, gn), along = new float[ArmTau], side = new float[ArmTau], fwd = new float[ArmTau] };
                    for (int k = 0; k < ArmTau; k++)
                    {
                        double tt = sw[i] + ArmTauStart + k * ArmTauStep;
                        V3 f = Interp(fr, h, tt);
                        V3 rel = InterpV(fr.t, fr.pos[h], tt) - InterpV(fr.t, fr.headPos, tt);
                        V3 pred = new V3(
                            hp.b[0] + hp.A[0] * f.x + hp.A[1] * f.y + hp.A[2] * f.z,
                            hp.b[1] + hp.A[3] * f.x + hp.A[4] * f.y + hp.A[5] * f.z,
                            hp.b[2] + hp.A[6] * f.x + hp.A[7] * f.y + hp.A[8] * f.z);
                        V3 r = rel - pred;
                        row.along[k] = (float)V3.Dot(r, d);
                        row.side[k] = (float)(V3.Dot(r, n) * sgn);
                        row.fwd[k] = (float)V3.Dot(r, fc);
                    }
                    rows.Add(row);
                }
            }
        }

        static ArmTemplateSet BuildArm(List<ArmRow> rows)
        {
            var set = new ArmTemplateSet { tauStart = (float)ArmTauStart, tauStep = (float)ArmTauStep };
            for (int dir = 0; dir < 3; dir++)
                for (int gi = 0; gi + 1 < ArmGapBins.Length; gi++)
                {
                    var sel = rows.Where(r => r.dir == dir && r.gap >= ArmGapBins[gi] && r.gap < ArmGapBins[gi + 1]).ToList();
                    if (sel.Count < 50) continue;
                    var g = new ArmTemplateData { dir = dir, gap0 = (float)ArmGapBins[gi], gap1 = (float)ArmGapBins[gi + 1], n = sel.Count,
                                                  along = new float[ArmTau], side = new float[ArmTau], fwd = new float[ArmTau] };
                    var buf = new float[sel.Count];
                    for (int k = 0; k < ArmTau; k++)
                    {
                        for (int j = 0; j < sel.Count; j++) buf[j] = sel[j].along[k];
                        g.along[k] = (float)Math.Round(Median(buf), 4);
                        for (int j = 0; j < sel.Count; j++) buf[j] = sel[j].side[k];
                        g.side[k] = (float)Math.Round(Median(buf), 4);
                        for (int j = 0; j < sel.Count; j++) buf[j] = sel[j].fwd[k];
                        g.fwd[k] = (float)Math.Round(Median(buf), 4);
                    }
                    set.groups.Add(g);
                }
            return set;
        }

        // =====================================================================
        //  反手扭轉 (roll_offset_templates.py): 切塊前後真人扭轉 - 指向模型扭轉 的圓平均, 乘一致性 R
        // =====================================================================
        sealed class RollAcc
        {
            readonly double[,,] re = new double[2, 9, RollTau], im = new double[2, 9, RollTau];
            readonly int[,] cnt = new int[2, 9];

            public void Accumulate(Frames fr, BsorReplay rep, BotPlayModel model)
            {
                int n = fr.t.Length;
                for (int h = 0; h < 2; h++)
                {
                    var hp = model.Hand(h == 0);
                    var zr = new double[n]; var zi = new double[n];
                    for (int k = 0; k < n; k++)
                    {
                        V3 f = fr.fwd[h][k];
                        double[] F = Feats(f);
                        double pc = 0, ps = 0;
                        for (int j = 0; j < 10; j++) { pc += hp.rollCos[j] * F[j]; ps += hp.rollSin[j] * F[j]; }
                        double dr = RollOf(fr.rot[h][k], f) - Math.Atan2(ps, pc);
                        zr[k] = Math.Cos(dr); zi[k] = Math.Sin(dr);
                    }
                    foreach (var note in rep.notes)
                    {
                        if (note.type != 0 || note.Color != h) continue;
                        int cd = note.CutDirection;
                        if (cd < 0 || cd > 8) continue;
                        double ts = note.time + RollTauStart, te = note.time + RollTauStart + (RollTau - 1) * RollTauStep;
                        if (ts < fr.t[0] || te > fr.t[n - 1]) continue;
                        for (int k = 0; k < RollTau; k++)
                        {
                            double tt = note.time + RollTauStart + k * RollTauStep;
                            double a = InterpScalar(fr.t, zr, tt), b = InterpScalar(fr.t, zi, tt);
                            double len = Math.Sqrt(a * a + b * b);
                            if (len < 1e-9) continue;
                            re[h, cd, k] += a / len; im[h, cd, k] += b / len;
                        }
                        cnt[h, cd]++;
                    }
                }
            }

            public RollOffsetSet Solve()
            {
                var s = new RollOffsetSet { tauStart = (float)RollTauStart, tauStep = (float)RollTauStep, data = new float[2][][] };
                for (int h = 0; h < 2; h++)
                {
                    s.data[h] = new float[9][];
                    for (int cd = 0; cd < 9; cd++)
                    {
                        s.data[h][cd] = new float[RollTau];
                        if (cnt[h, cd] < 20) continue;
                        for (int k = 0; k < RollTau; k++)
                        {
                            double mr = re[h, cd, k] / cnt[h, cd], mi = im[h, cd, k] / cnt[h, cd];
                            double R = Math.Sqrt(mr * mr + mi * mi);
                            s.data[h][cd][k] = (float)Math.Round(Math.Atan2(mi, mr) * Rad2Deg * R, 1);
                        }
                    }
                }
                return s;
            }
        }

        // =====================================================================
        //  數學工具
        // =====================================================================
        const double Rad2Deg = 180.0 / Math.PI;
        static double Clamp(double v, double a, double b) => v < a ? a : v > b ? b : v;

        static double[] Feats(V3 f) => new[] { 1, f.x, f.y, f.z, f.x * f.x, f.y * f.y, f.z * f.z, f.x * f.y, f.y * f.z, f.x * f.z };

        // 以 "+z 到 f 的最小旋轉" 搬運過去的 +y 為參考, 手柄 up 繞 f 的角度
        static double RollOf(Q4 q, V3 f)
        {
            V3 u = q.Rotate(V3.Y);
            V3 ax = new V3(-f.y, f.x, 0);           // cross(z, f)
            double s = ax.Length, c = f.z;
            ax = s > 1e-9 ? ax * (1 / s) : new V3(0, 0, 0);
            V3 r = V3.Y * c + V3.Cross(ax, V3.Y) * s + ax * (V3.Dot(ax, V3.Y) * (1 - c));
            return Math.Atan2(V3.Dot(V3.Cross(r, u), f), V3.Dot(r, u));
        }

        static V3 Interp(Frames fr, int h, double tt)
        {
            double[] t = fr.t;
            var f = fr.fwd[h];
            if (tt <= t[0]) return f[0];
            if (tt >= t[t.Length - 1]) return f[t.Length - 1];
            int i = Array.BinarySearch(t, tt);
            if (i >= 0) return f[i];
            i = ~i;
            double w = (tt - t[i - 1]) / (t[i] - t[i - 1]);
            return (f[i - 1] * (1 - w) + f[i] * w).Normalized();
        }

        static double InterpScalar(double[] t, double[] v, double tt)
        {
            if (tt <= t[0]) return v[0];
            if (tt >= t[t.Length - 1]) return v[t.Length - 1];
            int i = Array.BinarySearch(t, tt);
            if (i >= 0) return v[i];
            i = ~i;
            double w = (tt - t[i - 1]) / (t[i] - t[i - 1]);
            return v[i - 1] * (1 - w) + v[i] * w;
        }

        static void Unwrap(double[] a)
        {
            for (int i = 1; i < a.Length; i++)
            {
                double d = a[i] - a[i - 1];
                if (d > Math.PI) a[i] -= 2 * Math.PI * Math.Round(d / (2 * Math.PI));
                else if (d < -Math.PI) a[i] -= 2 * Math.PI * Math.Round(d / (2 * Math.PI));
            }
        }

        static double Median(float[] v)
        {
            var c = (float[])v.Clone();
            Array.Sort(c);
            int n = c.Length;
            return n % 2 == 1 ? c[n / 2] : 0.5 * (c[n / 2 - 1] + c[n / 2]);
        }

        // 解正規方程 (XtX) W = XtY, 高斯消元 + 部分主元
        static double[,] SolveLS(double[,] xtx, double[,] xty, int n, int m)
        {
            var A = new double[n, n + m];
            for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) A[i, j] = xtx[i, j]; for (int j = 0; j < m; j++) A[i, n + j] = xty[i, j]; }
            for (int i = 0; i < n; i++) A[i, i] += 1e-9;       // 防止奇異
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (piv != col) for (int j = 0; j < n + m; j++) { var tmp = A[col, j]; A[col, j] = A[piv, j]; A[piv, j] = tmp; }
                double d = A[col, col];
                if (Math.Abs(d) < 1e-15) continue;
                for (int j = 0; j < n + m; j++) A[col, j] /= d;
                for (int r = 0; r < n; r++)
                {
                    if (r == col) continue;
                    double k = A[r, col];
                    if (k == 0) continue;
                    for (int j = 0; j < n + m; j++) A[r, j] -= k * A[col, j];
                }
            }
            var W = new double[n, m];
            for (int i = 0; i < n; i++) for (int j = 0; j < m; j++) W[i, j] = A[i, n + j];
            return W;
        }
    }

    // ---- 雙精度小向量/四元數 (訓練用, 不依賴 Unity) ----
    public struct V3
    {
        public double x, y, z;
        public V3(double x, double y, double z) { this.x = x; this.y = y; this.z = z; }
        public static readonly V3 Y = new V3(0, 1, 0), Z = new V3(0, 0, 1);
        public static V3 From(float[] p) => new V3(p[0], p[1], p[2]);
        public static V3 operator +(V3 a, V3 b) => new V3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static V3 operator -(V3 a, V3 b) => new V3(a.x - b.x, a.y - b.y, a.z - b.z);
        public static V3 operator *(V3 a, double k) => new V3(a.x * k, a.y * k, a.z * k);
        public static double Dot(V3 a, V3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static V3 Cross(V3 a, V3 b) => new V3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public double Length => Math.Sqrt(x * x + y * y + z * z);
        public V3 Normalized() { double l = Length; return l > 1e-12 ? this * (1 / l) : this; }
    }

    public struct Q4
    {
        public double x, y, z, w;
        public Q4(double x, double y, double z, double w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Q4 From(float[] p) => new Q4(p[3], p[4], p[5], p[6]);
        public Q4 Normalized() { double l = Math.Sqrt(x * x + y * y + z * z + w * w); return l > 1e-12 ? new Q4(x / l, y / l, z / l, w / l) : this; }
        public static Q4 operator *(Q4 a, Q4 b) => new Q4(
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
        public V3 Rotate(V3 v)
        {
            var u = new V3(x, y, z);
            var uv = V3.Cross(u, v); var uuv = V3.Cross(u, uv);
            return v + (uv * w + uuv) * 2;
        }
    }
}
