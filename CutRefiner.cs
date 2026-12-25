using System;
using System.Collections.Generic;
using UnityEngine;

namespace BotPlay
{
    /// <summary>
    /// 照遊戲的判定修整生成好的動作, 讓每一刀拿滿分. 模擬 (GameRules.Judge) 和伺服器重算是同一套, 所以直接對模擬結果修, 修完重新模擬, 重複到收斂.
    ///  Extend (躲頭 / 躲炸彈之前): 前揮不到 100° 或後揮不到 60° 的刀, 把折返點拉遠.
    ///  Refine (最後一步): 每一刀的切面拉到方塊中心.
    /// 兩個修正都是很平滑的小角度轉動, 不會抖: 取代了原本照間隔硬放大幅度 (快速來回揮時劍會甩一整圈) 和命中前後硬壓進揮刀平面 (滑塊會打勾) 的做法.
    /// 22 張譜平均 97.64% -> 99.9%, 劍尖的高頻成分反而少 20%.
    /// </summary>
    public static class CutRefiner
    {
        // ================= 切面拉到方塊中心 =================
        public static bool Center = true;
        public static int Iterations = 12;        // 最多修幾次
        public static float Good = 0.004f;        // 全部的刀都在這以內就停 (米; 1 cm 以內就是 15 分)
        public static float Tau = 0.025f;         // 修正的時間寬度 (秒, 高斯 sigma)
        public static float Amp = 0.06f;          // 預期的修正幅度 (弧度), 越小越不願意動
        public static float Sigma = 0.002f;       // 切面距離要準到多少 (米)
        const float MaxDist = 0.25f;              // 一次最多修這麼多距離 (米)
        const float MaxTurn = 0.35f;              // 每一幀總共最多轉幾弧度 (20°; 一般譜的中位數 0.6°, 99% 在 8° 以內, 只有切不到的怪排列會碰到這個上限)

        const int PairFrames = 6;                 // 同一隻手這麼多幀以內的兩刀要一起看 (同一筆的疊塊 / 滑塊)
        const float MaxSlant = 1.2f;              // 兩刀之間劍最多歪著走的斜率 (tan 50°; 遊戲容許方向差 60°). 試過 0.36 / 0.7 / 2.0

        struct Row { public int j; public Vector3 c, g1, g0; public double d; }

        /// <summary>
        /// 每一刀算出切面離中心多少, 解一條平滑的小角度修正 (以手柄為軸轉劍) 讓所有刀的距離都變成 0.
        /// 修正用高斯核展開 (高斯過程迴歸), 是滿足所有刀的解裡幅度最小、最平滑的一條, 靠得很近的刀一起解; 離方塊遠的地方自然淡到 0.
        /// 切點偏移的個人習慣有開 (NoteSwingPlanner.CutOffsetScale) 時瞄準偏移後的點. 回傳切面離目標的平均距離 (米)
        /// </summary>
        public static float Refine(MotionFrames m)
        {
            var offset = NoteSwingPlanner.CutOffsetScale != 0f ? new Dictionary<NoteData, Vector3>(new BotPlayMath.RefEq()) : null;
            if (offset != null) foreach (var l in new[] { m.leftSwings, m.rightSwings }) foreach (var sw in l) offset[sw.note] = sw.target - sw.noteCenter;
            var turned = new[] { new Vector3[m.count], new Vector3[m.count] };
            for (int it = 0; ; it++)
            {
                var blades = Blades(m, 0f);
                var rows = new[] { new List<Row>(), new List<Row>() };
                double sum = 0; int cnt = 0; float worst = 0f;
                foreach (var s in m.judge.Simulate(blades[0], blades[1]))
                {
                    if (s.res != GameRules.CutResult.Good || s.frame < 2 || MotionGenerator.MaxCutScore(s.note.scoringType) <= 20) continue;   // 鏈條切片固定 20 分
                    Vector3 c = offset != null && offset.TryGetValue(s.note, out var o) ? s.pos + o : s.pos;
                    rows[s.hand].Add(MakeRow(blades[s.hand], s.frame, c));
                }
                for (int h = 0; h < 2; h++)
                {
                    rows[h].Sort((x, y) => x.j.CompareTo(y.j));
                    ShareOffset(rows[h], blades[h]);
                    foreach (var row in rows[h]) { float off = (float)Math.Abs(row.d); sum += off; cnt++; worst = Mathf.Max(worst, off); }
                }
                if (!Center || it >= Iterations || worst < Good) return cnt > 0 ? (float)(sum / cnt) : 0f;
                for (int h = 0; h < 2; h++) if (rows[h].Count > 0) Solve(rows[h], h == 0 ? m.leftRot : m.rightRot, turned[h], m.dt);
            }
        }

        // back = 0: m.leftPos / rightPos 已經是手柄; > 0: 還是手腕, 手柄在前面這麼遠
        static GameRules.Blade[] Blades(MotionFrames m, float back)
        {
            Vector3[] Grip(Vector3[] pos, Quaternion[] rot)
            {
                if (back == 0f) return pos;
                var p = new Vector3[pos.Length]; for (int k = 0; k < p.Length; k++) p[k] = pos[k] + rot[k] * Vector3.forward * back;
                return p;
            }
            return new[] { new GameRules.Blade(Grip(m.leftPos, m.leftRot), m.leftRot, m.t0, m.dt), new GameRules.Blade(Grip(m.rightPos, m.rightRot), m.rightRot, m.t0, m.dt) };
        }

        static float Dist(Vector3 p1, Vector3 f1, Vector3 p0, Vector3 f0, Vector3 c)
        {
            Vector3 n = Vector3.Cross(f1, p0 + f0 * (0.5f * GameRules.BladeLen) - p1);
            float l = n.magnitude;
            return l > 1e-7f ? Vector3.Dot(c - p1, n) / l : 0f;
        }

        // 第 j 幀的切面 = 這一幀的劍身 + 上一幀劍身的中點. g1 / g0 = 這兩幀的劍各轉一點點 (世界座標的旋轉向量) 時距離的變化
        static Row MakeRow(GameRules.Blade b, int j, Vector3 c)
        {
            Vector3 p1 = b.bot[j], f1 = b.top[j] - p1, p0 = b.bot[j - 1], f0 = b.top[j - 1] - p0;
            const float E = 0.002f;
            float D(Vector3 r, bool cur, float e) => cur ? Dist(p1, f1 + Vector3.Cross(r, f1) * e, p0, f0, c) : Dist(p1, f1, p0, f0 + Vector3.Cross(r, f0) * e, c);
            float G(Vector3 r, bool cur) => (D(r, cur, E) - D(r, cur, -E)) / (2f * E);
            Vector3 Grad(bool cur) => new Vector3(G(Vector3.right, cur), G(Vector3.up, cur), G(Vector3.forward, cur));
            return new Row { j = j, c = c, g1 = Grad(true), g0 = Grad(false), d = Dist(p1, f1, p0, f0, c) };
        }

        // 幾乎同時的兩刀, 方塊左右並排 (和揮的方向垂直): 一刀不可能兩顆都過中心, 硬要對準的話劍會在一兩幀內橫移, 方向就錯了.
        // 劍順著揮的同時最多橫移 MaxSlant * 走過的距離; 剩下的兩顆平分 (從中間穿過去)
        static void ShareOffset(List<Row> rows, GameRules.Blade b)
        {
            int n = rows.Count; var target = new double[n]; bool any = false;
            for (int pass = 0; pass < 4; pass++)
                for (int i = 0; i < n; i++)
                    for (int k = i + 1; k < n && rows[k].j - rows[i].j <= PairFrames; k++)
                    {
                        Vector3 nrm = (b.nrm[rows[i].j] + b.nrm[rows[k].j]).normalized;
                        double free = MaxSlant * (b.top[rows[k].j] - b.top[rows[i].j]).magnitude;
                        double need = Vector3.Dot(rows[k].c - rows[i].c, nrm) - (target[k] - target[i]);   // 兩刀之間要橫移多少
                        double over = need > free ? need - free : need < -free ? need + free : 0;
                        if (over == 0) continue;
                        target[k] += over * 0.5; target[i] -= over * 0.5; any = true;
                    }
            if (any) for (int i = 0; i < n; i++) { var r = rows[i]; r.d -= target[i]; rows[i] = r; }
        }

        // 修正 r(t) = Σ a_i (g1_i k(t - t_i) + g0_i k(t - t_i + dt)), 解 (K + s²) a = -d. 核離遠了就是 0, 所以是帶狀矩陣 (Cholesky)
        static void Solve(List<Row> rows, Quaternion[] rot, Vector3[] turned, float dt)
        {
            int n = rows.Count, w = (int)Math.Ceiling(5.0 * Tau / dt) + 1, bw = 0;
            var kern = new double[w + 2];
            for (int i = 0; i <= w; i++) { double u = i * dt / Tau; kern[i] = Amp * Amp * Math.Exp(-0.5 * u * u); }
            double K(int d) { d = Math.Abs(d); return d > w ? 0 : kern[d]; }
            for (int i = 0, lo = 0; i < n; i++) { while (rows[i].j - rows[lo].j > w + 1) lo++; bw = Math.Max(bw, i - lo); }
            var L = new double[n, bw + 1];   // L[i, i - j]
            for (int i = 0; i < n; i++)
                for (int j = Math.Max(0, i - bw); j <= i; j++)
                {
                    Row a = rows[i], b = rows[j]; int x = a.j - b.j;
                    double v = ((double)Vector3.Dot(a.g1, b.g1) + Vector3.Dot(a.g0, b.g0)) * K(x) + Vector3.Dot(a.g1, b.g0) * K(x + 1) + Vector3.Dot(a.g0, b.g1) * K(x - 1);
                    if (i == j) v += Sigma * (double)Sigma;
                    for (int k = Math.Max(0, i - bw); k < j; k++) if (j - k <= bw) v -= L[i, i - k] * L[j, j - k];
                    L[i, i - j] = i == j ? Math.Sqrt(Math.Max(v, 1e-12)) : v / L[j, 0];
                }
            var y = new double[n];
            for (int i = 0; i < n; i++) { double v = -Math.Max(-MaxDist, Math.Min(MaxDist, rows[i].d)); for (int k = Math.Max(0, i - bw); k < i; k++) v -= L[i, i - k] * y[k]; y[i] = v / L[i, 0]; }
            for (int i = n - 1; i >= 0; i--) { double v = y[i]; for (int k = i + 1; k < Math.Min(n, i + bw + 1); k++) v -= L[k, k - i] * y[k]; y[i] = v / L[i, 0]; }

            var r = new Vector3[rot.Length];
            for (int i = 0; i < n; i++)
                for (int k = Math.Max(0, rows[i].j - w); k <= Math.Min(rot.Length - 1, rows[i].j + w); k++)
                    r[k] += rows[i].g1 * (float)(y[i] * K(k - rows[i].j)) + rows[i].g0 * (float)(y[i] * K(k - rows[i].j + 1));
            for (int k = 0; k < rot.Length; k++)
            {
                // 繞劍身自己的分量沒有用, 去掉 (不多扭)
                Vector3 f = rot[k] * Vector3.forward, sum = turned[k] + r[k] - f * Vector3.Dot(r[k], f);
                if (sum.magnitude > MaxTurn) sum *= MaxTurn / sum.magnitude;
                Turn(ref rot[k], sum - turned[k]);
                turned[k] = sum;
            }
        }

        static void Turn(ref Quaternion q, Vector3 r)
        {
            float a = r.magnitude;
            if (a > 1e-6f) q = (Quaternion.AngleAxis(a * Mathf.Rad2Deg, r / a) * q).normalized;
        }

        // ================= 前揮 / 後揮不夠時把折返點拉遠 =================
        public static bool Swings = true;
        public static int SwingIterations = 6;
        public static float PreTarget = 1.03f, PostTarget = 1.05f;   // 計分要 1.0 (前揮 100°, 後揮 60°), 多留一點
        public static float MaxExtend = 110f;        // 一個折返點最多多拉幾度
        public static float MaxSwingSpeed = 6000f;   // 拉遠後劍身最快轉幾度 / 秒 (世界前幾名在最快的段落約 6000)
        const float MaxReach = 0.20f;                // 折返點離切的那一刻最遠多久 (秒)
        const float ReachOver = 14f;                 // 拉遠後劍的指向最多超過真人上限 (p99) 幾度 (生成器的軟限位最多到 20)
        const float HeadKeep = 0.24f;                // 拉遠後劍身離頭心至少這麼遠 (躲頭從 0.26 開始推, 0.20 是底線)
        // 同方向連兩刀 (要先拉回來再揮): 方向內積 / 間隔在這以內時, 收勢放在間隔的前段、拉回放在後段 (各占間隔的比例, 半寬), 不然兩個鼓起互相抵消
        const float ResetDot = 0.2f, ResetGap = 0.35f, ResetPre = 0.38f, ResetPost = 0.22f;

        // 一筆 (一刀可以切好幾顆): 第一顆量前揮, 最後一顆量後揮
        sealed class Stroke
        {
            public GameRules.NoteSim first, last; public Vector3 dirFirst, dirLast;   // 規劃的揮動方向
            public float before, after, addPre, addPost;                               // 目前的前揮 / 後揮, 已經拉了幾度
        }

        /// <summary>
        /// 每一刀照遊戲的算法量前揮 / 後揮, 不夠的就在前一刀和這一刀中間 (折返點) 加一個平滑的鼓起, 把劍沿著揮刀的面多拉開不夠的角度.
        /// 鼓起在兩刀切的瞬間都是 0 (連速度也是 0), 不影響切的位置. 來回揮時同一個折返點同時加長上一刀的後揮和下一刀的前揮.
        /// 人的關節轉不到、或會太靠近頭的地方不拉. 在躲頭 / 躲炸彈之前呼叫: 這時 m.leftPos / rightPos 還是手腕, 以手腕為軸轉
        /// </summary>
        public static void Extend(MotionFrames m)
        {
            if (!Swings) return;
            var known = new Dictionary<NoteData, Stroke>(new BotPlayMath.RefEq());
            for (int it = 0; it < SwingIterations; it++)
            {
                var blades = Blades(m, HumanModel.PommelOffset);
                var by = new Dictionary<NoteData, GameRules.NoteSim>(new BotPlayMath.RefEq());
                foreach (var s in m.judge.Simulate(blades[0], blades[1])) if (s.res == GameRules.CutResult.Good) by[s.note] = s;
                bool changed = false;
                for (int h = 0; h < 2; h++)
                {
                    var add = new Vector3[m.count];
                    if (!ExtendHand(m, h, blades[h], Strokes(h == 0 ? m.leftSwings : m.rightSwings, by, known, blades[h]), add)) continue;
                    changed = true;
                    var rot = h == 0 ? m.leftRot : m.rightRot;
                    for (int k = 0; k < rot.Length; k++) Turn(ref rot[k], add[k]);
                }
                if (!changed) return;
            }
        }

        static List<Stroke> Strokes(List<NoteSwingData> swings, Dictionary<NoteData, GameRules.NoteSim> by, Dictionary<NoteData, Stroke> known, GameRules.Blade b)
        {
            var res = new List<Stroke>(); Stroke cur = null;
            foreach (var sw in swings)
            {
                if (!sw.isChainedWithPrev) cur = null;
                if (!by.TryGetValue(sw.note, out var s)) continue;
                if (cur == null)
                {
                    if (!known.TryGetValue(sw.note, out cur)) known[sw.note] = cur = new Stroke();
                    cur.first = s; cur.dirFirst = sw.swingDir; res.Add(cur);
                }
                cur.last = s; cur.dirLast = sw.swingDir;
            }
            foreach (var st in res)
            {
                st.before = GameRules.EvalCut(b, st.first.frame, st.first.pos, st.first.forward).before;
                st.after = GameRules.EvalCut(b, st.last.frame, st.last.pos, st.last.forward).after;
            }
            return res;
        }

        static bool ExtendHand(MotionFrames m, int h, GameRules.Blade b, List<Stroke> strokes, Vector3[] add)
        {
            bool any = false;
            for (int k = 0; k <= strokes.Count; k++)
            {
                // 第 k-1 筆和第 k 筆之間: 前一筆的後揮、這一筆的前揮
                var p = k > 0 ? strokes[k - 1] : null; var q = k < strokes.Count ? strokes[k] : null;
                if (q != null && NoteSwingPlanner.SafeNotesHard.Contains(q.first.note)) continue;   // 故意揮小一點的刀 (揮大會來不及)
                int f0 = p != null ? p.last.frame : 0, f1 = q != null ? q.first.frame : m.count - 1;
                bool reset = p != null && q != null && Vector3.Dot(p.dirLast, q.dirFirst) > ResetDot && (f1 - f0) * m.dt < ResetGap;
                if (q != null && RatesPre(q.first.note) && q.before < PreTarget - 0.01f)
                    any |= Bump(m, h, b, add, f1, f0, -1, (PreTarget - q.before) * 100f, reset, q.dirFirst, ref q.addPre);
                if (p != null && RatesPost(p.last.note) && p.after < PostTarget - 0.01f)
                    any |= Bump(m, h, b, add, f0, f1, +1, (PostTarget - p.after) * 60f, reset, p.dirLast, ref p.addPost);
            }
            return any;
        }

        static bool RatesPre(NoteData n) { var t = n.scoringType; return t == NoteData.ScoringType.Normal || t == NoteData.ScoringType.ArcHead || t == NoteData.ScoringType.ChainHead; }
        static bool RatesPost(NoteData n) { var t = n.scoringType; return t == NoteData.ScoringType.Normal || t == NoteData.ScoringType.ArcTail; }

        // 在切的那一幀 k 之前 (dir = -1) / 之後 (+1), 到相鄰那一刀 other 之間加鼓起 (1 - u²)³, 把劍沿揮刀的面拉開 deg 度
        static bool Bump(MotionFrames m, int h, GameRules.Blade b, Vector3[] add, int k, int other, int dir, float deg, bool reset, Vector3 plan, ref float total)
        {
            float gap = Math.Abs(k - other) * b.dt;
            if (gap < 4f * b.dt) return false;
            float reach;
            if (reset) reach = Mathf.Min((dir < 0 ? ResetPre : ResetPost) * gap, MaxReach);
            else
            {
                // 折返點 = 掃過的面和切的那一幀差超過 90° 的地方
                int r = k;
                while (r > 1 && r < b.n - 1 && Math.Abs(r - k) * b.dt < MaxReach) { r += dir; if (Vector3.Angle(b.nrm[r], b.nrm[k]) > 90f) break; }
                reach = Mathf.Clamp(Math.Abs(r - k) * b.dt, Mathf.Min(0.35f * gap, MaxReach), Mathf.Min(0.5f * gap, MaxReach));
            }
            float w = reach / b.dt, c = k + dir * w;
            int j0 = Mathf.Max(1, Mathf.CeilToInt(c - w)), j1 = Mathf.Min(b.n - 1, Mathf.FloorToInt(c + w));
            float Shape(int j) { float u = (j - c) / w, q = Mathf.Max(0f, 1f - u * u); return q * q * q; }

            float peak = 0f; for (int j = j0; j <= j1; j++) peak = Mathf.Max(peak, b.ang[j] / b.dt);
            deg = Mathf.Min(deg, Mathf.Min((MaxSwingSpeed - peak) * reach / 1.717f, MaxExtend - total));   // (1 - u²)³ 的最大斜率 1.717
            if (deg < 0.2f) return false;

            // 轉軸: 沿著揮的方向往前轉 = 切面法線的反方向. 同方向連兩刀時原本的路徑幾乎沒有拉回來, 切的那一幀的面不可靠, 照規劃的方向
            Vector3 axis = -b.nrm[k];
            if (reset) { Vector3 pa = Vector3.Cross(b.top[k] - b.bot[k], plan); if (pa.sqrMagnitude > 1e-4f) axis = pa.normalized; }
            axis *= dir;

            // 手轉得到、離頭夠遠的範圍內才拉 (原本就超過的不要更超過)
            float ok = 1f;
            for (int j = j0; j <= j1 && ok > 0.05f; j += 2)
            {
                float q = Shape(j); if (q < 0.1f) continue;
                Vector3 f0 = b.top[j] - b.bot[j], wrist = b.bot[j] - f0 * HumanModel.PommelOffset, head = m.headPos[j] - m.headRot[j] * new Vector3(0f, 0f, MotionGenerator.HeadCenterBack);
                float over = Mathf.Max(HumanModel.OverLimit(h == 0, f0), ReachOver), near = Mathf.Min(HeadDist(wrist, f0, head), HeadKeep);
                for (; ok > 0.05f; ok -= 0.1f)
                {
                    Vector3 f1 = Quaternion.AngleAxis(deg * ok * q, axis) * f0;
                    if (HumanModel.OverLimit(h == 0, f1) <= over && HeadDist(wrist, f1, head) >= near) break;
                }
            }
            deg *= Mathf.Max(0f, ok);
            if (deg < 0.2f) return false;
            total += deg;
            for (int j = j0; j <= j1; j++)
            {
                // 同一個折返點兩刀都要往同一邊拉: 取大的, 不要加兩次
                float v = deg * Mathf.Deg2Rad * Shape(j), along = Vector3.Dot(add[j], axis);
                add[j] += axis * (along > 0f ? Mathf.Max(0f, v - along) : v);
            }
            return true;
        }

        static float HeadDist(Vector3 wrist, Vector3 f, Vector3 head)
        {
            float s = Mathf.Clamp(Vector3.Dot(head - wrist, f), 0f, HumanModel.PommelOffset + GameRules.BladeLen);
            return (wrist + f * s - head).magnitude;
        }
    }
}
