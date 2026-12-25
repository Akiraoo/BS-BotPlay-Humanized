using System;
using System.Collections.Generic;
using UnityEngine;

namespace BotPlay
{
    /// <summary>
    /// Beat Saber 本體的碰撞判定 (反編譯 Main.dll + 讀資源檔得到, 用真人回放驗證過: 重建的切面和遊戲記錄的一樣, 炸彈判定和記錄一致).
    ///  劍: 下端 = 回放記錄的手柄位置, 上端 = 下端 + 指向 * 1.0 m.
    ///  每幀 NoteCutter: ThreePointsToBox(上端, 下端, 上一幀劍身中點) 得到一片零厚度的長方形, 和碰撞體做 OverlapBox.
    ///  炸彈: 半徑 0.18 的球, 半跳 (note.time) 之後就不能被碰到.
    ///  方塊在半跳時: 深度 0.90 + 頭的 z, 高度 [0.85, 1.4, 1.9] + clamp((身高 - 1.8) / 2, -0.2, 0.6), 之前沿拋物線從 [0.25, 0.85, 1.45] 跳上來
    ///  (從第幾層跳看同一時間同一軌下面有幾個物件, 單獨一顆都從最底層跳, 見 SetJumpLayers).
    ///  2026-12-24 用 22 份伺服器重算過的 bot 回放反推方塊位置核對: x / z 誤差 0, y 誤差 1 mm; 前揮 / 後揮 / 切面距離照遊戲的 SaberSwingRatingCounter 算 (EvalCut).
    /// </summary>
    public static class GameRules
    {
        public const float BladeLen = 1f;
        public const float BombRadius = 0.18f;
        public const float NoteZ = 0.90f;
        static readonly float[] High = { 0.85f, 1.4f, 1.9f };
        static readonly float[] Start = { 0.25f, 0.85f, 1.45f };

        public static float JumpOffsetY => Mathf.Clamp((BotPlayMath.PlayerHeight - 1.8f) * 0.5f, -0.2f, 0.6f);

        static float LayerLerp(float[] a, float y)
        {
            if (y <= 0f) return a[0] + (a[1] - a[0]) * y;
            if (y >= 2f) return a[2] + (a[2] - a[1]) * (y - 2f);
            int i = (int)y; float u = y - i;
            return i >= 2 ? a[2] : a[i] + (a[i + 1] - a[i]) * u;
        }

        // ================= 整排炸彈 = 一面牆 =================
        // 下排 / 上排同一時間連續 >= 3 顆炸彈是提示 (下排: 劍舉到上面, 像炸彈重置; 上排: 劍放到下面), 真人不會從炸彈中間或外側穿過.
        // 自己 224 份回放: 下排 1552 組, 劍身經過炸彈那一面時在 "牆裡" (炸彈中心以上 25 cm 內或更下面) 只有 1%; 生成器原本 18%
        // (劍往下伸, 從一排炸彈底下鑽過去). 做法: 加假的炸彈把相鄰炸彈中間和牆外側 (下排的下面 / 上排的上面) 補滿,
        // 只給躲避規劃用 (BombAvoider / 推開), 遊戲判定 (CountBombHits / 最後一道推開) 照樣只看真的炸彈.
        public static bool BombWalls = true;
        public static int WallMinRun = 3;
        public static float[] WallOuter = { 0.6f, 1.2f };   // 牆外側補幾層 (格), 下排 -0.6 / -1.2 格 = 離地約 0.4 / 0.1 m

        public static List<NoteData> WithWalls(List<NoteData> bombs, List<NoteData> notes, out int walls)
        {
            walls = 0;
            if (!BombWalls || bombs == null || bombs.Count < WallMinRun) return bombs;
            var res = new List<NoteData>(bombs);
            var sorted = new List<NoteData>(bombs); sorted.Sort((a, b) => a.time.CompareTo(b.time));
            int i = 0;
            while (i < sorted.Count)
            {
                int j = i;
                while (j + 1 < sorted.Count && sorted[j + 1].time - sorted[i].time < 0.005f) j++;
                float t = sorted[i].time;
                foreach (int layer in new[] { 0, 2 })
                {
                    var xs = new SortedSet<int>(); NoteData proto = null;
                    for (int k = i; k <= j; k++)
                    {
                        var b = sorted[k];
                        if (BotPlayMath.NoteCoords.ContainsKey(b)) continue;
                        Vector2 g = BotPlayMath.NoteGrid(b);   // Mapping Extensions 的精確座標剛好落在格子上的也算
                        if (Mathf.Abs(g.y - layer) > 0.01f || g.x < -0.01f || g.x > 3.01f || Mathf.Abs(g.x - Mathf.Round(g.x)) > 0.01f) continue;
                        xs.Add(Mathf.RoundToInt(g.x)); proto = b;
                    }
                    if (xs.Count < WallMinRun) continue;
                    var xl = new List<int>(xs);
                    for (int a = 0; a < xl.Count;)
                    {
                        int e = a; while (e + 1 < xl.Count && xl[e + 1] == xl[e] + 1) e++;
                        int x0 = xl[a], x1 = xl[e]; a = e + 1;
                        if (x1 - x0 + 1 < WallMinRun) continue;
                        // 同一時間同一排有方塊 (要從這排切): 不當成牆
                        bool note = false;
                        if (notes != null) foreach (var n in notes)
                            { Vector2 ng = BotPlayMath.NoteGrid(n); if (Mathf.Abs(n.time - t) < 0.005f && Mathf.Abs(ng.y - layer) < 0.5f && ng.x >= x0 - 1.01f && ng.x <= x1 + 1.01f) { note = true; break; } }
                        if (note) continue;
                        walls++;
                        float dir = layer == 0 ? -1f : 1f;
                        for (float x = x0; x <= x1 + 0.01f; x += 0.5f)
                        {
                            if (x != Mathf.Floor(x)) res.Add(Virtual(proto, x, layer));
                            foreach (float o in WallOuter) res.Add(Virtual(proto, x, layer + dir * o));
                        }
                    }
                }
                i = j + 1;
            }
            res.Sort((a, b) => a.time.CompareTo(b.time));
            return res;
        }

        static NoteData Virtual(NoteData proto, float x, float y)
        {
            var v = proto.CopyWith();
            BotPlayMath.NoteCoords[v] = new Vector2(x - 2f, y);   // NoteGrid 會 +2
            return v;
        }

        // ================= 從第幾層跳上來 =================
        static readonly Dictionary<NoteData, int> JumpFrom = new Dictionary<NoteData, int>(new BotPlayMath.RefEq());

        /// <summary>
        /// 遊戲的 BeatmapObjectsInTimeRowProcessor: 同一時間 (1 ms 內) 同一軌的方塊和炸彈由下往上排, 第幾個就從第幾層跳上來 ——
        /// 單獨一顆不管最後在哪一層都從最底層跳. 原本當成從自己那一層跳, 上排方塊提早切的時候高度差 1~3 cm
        /// </summary>
        public static void SetJumpLayers(List<NoteData> notes, List<NoteData> bombs)
        {
            JumpFrom.Clear();
            var all = new List<NoteData>();
            foreach (var l in new[] { notes, bombs })
                if (l != null) foreach (var n in l) if (n.gameplayType != NoteData.GameplayType.BurstSliderElement) all.Add(n);
            all.Sort((a, b) => a.time.CompareTo(b.time));
            for (int i = 0; i < all.Count;)
            {
                int j = i;
                while (j + 1 < all.Count && all[j + 1].time <= all[i].time + 0.001f) j++;
                for (int a = i; a <= j; a++)
                {
                    int below = 0;
                    if (j > i)
                    {
                        Vector2 ga = BotPlayMath.NoteGrid(all[a]);
                        for (int b = i; b <= j; b++)
                        {
                            if (b == a) continue;
                            Vector2 gb = BotPlayMath.NoteGrid(all[b]);
                            if (Mathf.Abs(gb.x - ga.x) < 0.01f && (gb.y < ga.y - 0.01f || (Mathf.Abs(gb.y - ga.y) <= 0.01f && b < a))) below++;
                        }
                    }
                    JumpFrom[all[a]] = Mathf.Min(below, 2);
                }
                i = j + 1;
            }
        }

        /// <summary>方塊 / 炸彈在歌曲時間 t 的位置 (njs: 方塊速度, hj: 半跳時間 = 反應時間, headZ: 那一幀頭的 z —— 遊戲裡方塊跟著頭前後移)</summary>
        public static Vector3 ObjectPos(NoteData n, float t, float njs, float hj, float headZ = 0f)
        {
            Vector2 g = BotPlayMath.NoteGrid(n);
            float dt = n.time - t;
            float yh = LayerLerp(High, g.y) + JumpOffsetY, y0 = JumpFrom.TryGetValue(n, out int jl) ? Start[jl] : LayerLerp(Start, g.y);
            float grav = hj > 0.01f ? 2f * (yh - y0) / (hj * hj) : 0f;
            return new Vector3((g.x - 1.5f) * 0.6f, yh - 0.5f * grav * dt * dt, NoteZ + headZ + njs * dt);
        }

        /// <summary>點 c 到這一幀劍掃過的長方形 (遊戲的 ThreePointsToBox) 的距離</summary>
        public static float SweepDist(Vector3 c, Vector3 top, Vector3 bot, Vector3 prevMid)
        {
            Vector3 n = Vector3.Cross(bot - prevMid, top - prevMid);
            Vector3 u = top - bot; float len = u.magnitude; u /= len;
            if (n.sqrMagnitude < 1e-10f)
            {
                float s = Mathf.Clamp(Vector3.Dot(c - bot, u), 0f, len);
                return (bot + u * s - c).magnitude;
            }
            n.Normalize();
            Vector3 v = Vector3.Cross(u, n);
            float w = Mathf.Abs(Vector3.Dot(prevMid - top, v));
            Vector3 cen = (top + bot) * 0.5f - v * (w * 0.5f);
            Vector3 r = c - cen;
            float a = Mathf.Clamp(Vector3.Dot(r, u), -len * 0.5f, len * 0.5f);
            float b = Mathf.Clamp(Vector3.Dot(r, v), -w * 0.5f, w * 0.5f);
            return (r - u * a - v * b).magnitude;
        }

        // ================= 最後一道: 照遊戲判定躲炸彈 =================
        public static bool BombCheck = true;
        public static float BombTarget = 0.25f;     // 掃過的區域離炸彈中心至少這麼遠 (碰撞 0.18; 真人沒撞到時最近約 0.20~0.38)
        public static float BombSpread = 0.025f;    // 推開的轉動往前後幾幀擴散 (高斯 sigma, 秒)
        public static float BombMaxIter = 8;

        /// <summary>
        /// 照遊戲的判定檢查每一幀, 太近就以手柄為軸把劍轉開 (前後幾幀平滑分攤).
        /// 回傳 (仍然會撞到的炸彈數, 推過的次數)
        /// </summary>
        public static (int hit, int pushes) AvoidBombs(MotionFrames m, List<NoteData> bombs, float njs, float hj)
        {
            if (!BombCheck || bombs == null || bombs.Count == 0 || njs <= 0f) return (0, 0);
            var tg = new List<(NoteData n, int hand, float tEnd, float clear)>();
            foreach (var b in bombs) tg.Add((b, -1, b.time, BombTarget));
            int pushes = Push(m, tg, njs, hj);
            return (CountBombHits(m, bombs, njs, hj, BombRadius, out _), pushes);
        }

        /// <summary>另一隻手的方塊: 劍掃過的區域離它的中心至少這麼遠 (小碰撞盒 0.35 立方, 外接球半徑 0.30)</summary>
        public static float WrongNoteClear = 0.32f;

        /// <summary>照遊戲判定把劍轉開: 每個目標 (炸彈 / 別隻手的方塊) 在 tEnd 之前, hand (-1 = 兩手) 掃過的區域要離它 clear 以上</summary>
        public static int Push(MotionFrames m, List<(NoteData n, int hand, float tEnd, float clear)> targets, float njs, float hj)
        {
            if (targets == null || targets.Count == 0 || njs <= 0f) return 0;
            var bl = new List<(NoteData n, int hand, float tEnd, float clear)>(targets); bl.Sort((a, b) => a.n.time.CompareTo(b.n.time));
            float window = 1.4f / njs;   // 炸彈在 note.time 前這麼久以內才可能碰到 (深度 0.9 + 1.4 m)
            int sigmaF = Mathf.Max(1, Mathf.RoundToInt(BombSpread / m.dt));
            int pushes = 0;
            for (int iter = 0; iter < BombMaxIter; iter++)
            {
                int changed = 0;
                for (int h = 0; h < 2; h++)
                {
                    var pos = h == 0 ? m.leftPos : m.rightPos;
                    var rot = h == 0 ? m.leftRot : m.rightRot;
                    foreach (var tgt in bl)
                    {
                        if (tgt.hand >= 0 && tgt.hand != h) continue;
                        var b = tgt.n; float clear = tgt.clear;
                        int k0 = Mathf.Max(1, Mathf.CeilToInt((b.time - window - m.t0) / m.dt));
                        int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((tgt.tEnd - m.t0) / m.dt));
                        float worst = 9f; int wk = -1; Vector3 wc = Vector3.zero;
                        for (int k = k0; k <= k1; k++)
                        {
                            float t = m.t0 + k * m.dt;
                            Vector3 c = ObjectPos(b, t, njs, hj, m.headPos[k].z);
                            Vector3 bot = pos[k], top = bot + rot[k] * Vector3.forward * BladeLen;
                            Vector3 pm = (pos[k - 1] + (pos[k - 1] + rot[k - 1] * Vector3.forward * BladeLen)) * 0.5f;
                            float d = SweepDist(c, top, bot, pm);
                            if (d < worst) { worst = d; wk = k; wc = c; }
                        }
                        if (wk < 0 || worst >= clear) continue;
                        // 以手柄為軸, 把劍身往離開炸彈的方向轉 (這一幀和上一幀都會影響掃過的區域, 所以前後幾幀一起轉)
                        Vector3 f = rot[wk] * Vector3.forward, p0 = pos[wk];
                        float along = Mathf.Clamp(Vector3.Dot(wc - p0, f), 0.15f, BladeLen);
                        Vector3 perp = (p0 + f * along) - wc; perp -= f * Vector3.Dot(perp, f);
                        float pd = perp.magnitude;
                        Vector3 away = pd > 1e-4f ? perp / pd : Vector3.Cross(f, Vector3.forward).normalized;
                        float want = pd + (clear - worst) + 0.02f;
                        float delta = (Mathf.Atan2(want, along) - Mathf.Atan2(pd, along)) * Mathf.Rad2Deg;
                        Vector3 axis = Vector3.Cross(f, away);
                        if (axis.sqrMagnitude < 1e-8f) continue;
                        axis.Normalize();
                        for (int j = -3 * sigmaF; j <= 3 * sigmaF; j++)
                        {
                            int k = wk + j; if (k < 0 || k >= m.count) continue;
                            float wgt = Mathf.Exp(-0.5f * j * j / (float)(sigmaF * sigmaF));
                            rot[k] = Quaternion.AngleAxis(delta * wgt, axis) * rot[k];
                        }
                        changed++; pushes++;
                    }
                }
                if (changed == 0) break;
            }
            foreach (var tgt in bl)
                if (tgt.hand >= 0)
                {
                    var pos = tgt.hand == 0 ? m.leftPos : m.rightPos; var rot = tgt.hand == 0 ? m.leftRot : m.rightRot;
                    int k0 = Mathf.Max(1, Mathf.CeilToInt((tgt.n.time - window - m.t0) / m.dt));
                    int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((tgt.tEnd - m.t0) / m.dt));
                    float worst = 9f; int wk = -1;
                    for (int k = k0; k <= k1; k++)
                    {
                        Vector3 bot = pos[k], top = bot + rot[k] * Vector3.forward * BladeLen;
                        Vector3 pm = (pos[k - 1] + (pos[k - 1] + rot[k - 1] * Vector3.forward * BladeLen)) * 0.5f;
                        float d = SweepDist(ObjectPos(tgt.n, m.t0 + k * m.dt, njs, hj, m.headPos[k].z), top, bot, pm);
                        if (d < worst) { worst = d; wk = k; }
                    }
                    Plugin.Log?.Debug($"[GameRules] 躲別隻手的方塊 t={tgt.n.time:F2} 手 {tgt.hand}: 最近 {worst * 100f:F0} cm @ {(m.t0 + wk * m.dt - tgt.n.time) * 1000f:F0} ms");
                }
            return pushes;
        }

        /// <summary>照遊戲判定算會撞到幾顆炸彈 (clear 以內算撞到); minDist = 全部炸彈裡最近的距離</summary>
        public static int CountBombHits(MotionFrames m, List<NoteData> bombs, float njs, float hj, float clear, out float minDist, List<NoteData> which = null)
        {
            minDist = 9f; int hits = 0;
            if (bombs == null) return 0;
            float window = 1.4f / Mathf.Max(1f, njs);
            foreach (var b in bombs)
            {
                float best = 9f;
                for (int h = 0; h < 2; h++)
                {
                    var pos = h == 0 ? m.leftPos : m.rightPos;
                    var rot = h == 0 ? m.leftRot : m.rightRot;
                    int k0 = Mathf.Max(1, Mathf.CeilToInt((b.time - window - m.t0) / m.dt));
                    int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((b.time - m.t0) / m.dt));
                    for (int k = k0; k <= k1; k++)
                    {
                        float t = m.t0 + k * m.dt;
                        Vector3 bot = pos[k], top = bot + rot[k] * Vector3.forward * BladeLen;
                        Vector3 pm = (pos[k - 1] + (pos[k - 1] + rot[k - 1] * Vector3.forward * BladeLen)) * 0.5f;
                        best = Mathf.Min(best, SweepDist(ObjectPos(b, t, njs, hj, m.headPos[k].z), top, bot, pm));
                    }
                }
                if (best < clear) { hits++; which?.Add(b); }
                minDist = Mathf.Min(minDist, best);
            }
            return hits;
        }

        // ================= 方塊: 照遊戲判定模擬每顆有沒有好好被切到 =================
        public static bool NoteCheck = true;
        public enum CutResult { Good, Bad, Miss }
        public struct NoteSim
        {
            public NoteData note; public CutResult res; public int hand; public float time; public string why;
            public int frame;              // 被切到的那一幀
            public Vector3 pos, forward;   // 那一幀方塊的中心和朝向
            public float dirDev;           // 揮動方向偏離箭頭 (度)
        }
        static readonly float[] RollDeg = { 180f, 0f, -90f, 90f, -135f, 135f, -45f, 45f, 0f };

        static Vector3 Top(MotionFrames m, int h, int k) => (h == 0 ? m.leftPos : m.rightPos)[k] + (h == 0 ? m.leftRot : m.rightRot)[k] * Vector3.forward * BladeLen;
        static Vector3 Bot(MotionFrames m, int h, int k) => (h == 0 ? m.leftPos : m.rightPos)[k];

        /// <summary>一把劍每一幀的資料, 和遊戲的 SaberMovementData 一樣: 上端 / 下端, 這一幀掃過的面的法線, 劍身轉的角度, 平滑過的劍速</summary>
        public sealed class Blade
        {
            public readonly Vector3[] bot, top, nrm; public readonly float[] ang, spd;
            public readonly float t0, dt; public readonly int n;
            public Blade(Vector3[] pos, Quaternion[] rot, float t0, float dt)
            {
                n = pos.Length; this.t0 = t0; this.dt = dt;
                bot = pos; top = new Vector3[n]; nrm = new Vector3[n]; ang = new float[n]; spd = new float[n];
                for (int k = 0; k < n; k++) top[k] = pos[k] + rot[k] * Vector3.forward * BladeLen;
                Refresh(1, n - 1);
                for (int k = 1; k < n; k++)
                {
                    float v = Mathf.Min(100f, (top[k] - top[k - 1]).magnitude / dt);
                    spd[k] = Mathf.Lerp(spd[k - 1], v, dt * (v < spd[k - 1] ? 2f : 24f));
                }
            }
            /// <summary>劍的姿態改過之後重算 [a, b] 這幾幀的法線和角度 (top 要先更新)</summary>
            public void Refresh(int a, int b)
            {
                for (int k = Mathf.Max(1, a); k <= Mathf.Min(n - 1, b); k++)
                {
                    Vector3 u = top[k] - bot[k];
                    nrm[k] = Vector3.Cross(u, Mid(k - 1) - bot[k]).normalized;
                    ang[k] = Vector3.Angle(top[k - 1] - bot[k - 1], u);
                }
            }
            public Vector3 Mid(int k) => (top[k] + bot[k]) * 0.5f;
            public float Time(int k) => t0 + k * dt;
            /// <summary>第 k 幀掃過的面離 c 多遠 (有正負; 絕對值 = 遊戲的 cutDistanceToCenter)</summary>
            public float PlaneDist(int k, Vector3 c) => Vector3.Dot(c - bot[k], nrm[k]);
        }

        // 方塊飛行中的朝向 (遊戲的 NoteJump): 先歪一個照時間 / 位置選的角度再轉正, 同時越來越朝向頭 (高度往方塊拉 0.8)
        static readonly Vector3[] Spin =
        {
            new Vector3(-0.9543871f, -0.1183784f, 0.2741019f), new Vector3(0.7680854f, -0.08805521f, 0.6342642f),
            new Vector3(-0.6780157f, 0.306681f, -0.6680131f), new Vector3(0.1255014f, 0.9398643f, 0.3176546f),
            new Vector3(0.365105f, -0.3664974f, -0.8557909f), new Vector3(-0.8790653f, -0.06244748f, -0.4725934f),
            new Vector3(0.01886305f, -0.8065798f, 0.5908241f), new Vector3(-0.1455435f, 0.8901445f, 0.4318099f),
            new Vector3(0.07651193f, 0.9474725f, -0.3105508f), new Vector3(0.1306983f, -0.2508438f, -0.9591639f),
        };

        struct NoteSpin
        {
            Quaternion mid, end, rot; bool normal; float hj;
            public NoteSpin(NoteData n, int cd, float hj)
            {
                this.hj = hj; normal = n.gameplayType == NoteData.GameplayType.Normal;
                float roll = RollDeg[cd] + n.cutDirectionAngleOffset;
                end = Quaternion.Euler(0f, 0f, roll); mid = end;
                if (normal)
                {
                    Vector2 g = BotPlayMath.NoteGrid(n);
                    float y0 = Start[JumpFrom.TryGetValue(n, out int jl) ? jl : 0];
                    var r = Spin[Math.Abs(Mathf.RoundToInt(n.time * 10f + (g.x - 1.5f) * 0.6f * 2f + y0 * 2f) % Spin.Length)] * 20f;
                    mid = Quaternion.Euler(r.x, r.y, (roll < 0f ? roll + 360f : roll) + r.z);
                }
                rot = Quaternion.identity;
            }
            /// <summary>前進一幀; ago = 離半跳還有多久 (秒), c = 方塊位置, head = 頭的位置</summary>
            public Quaternion Step(float ago, Vector3 c, Vector3 head)
            {
                float u = 0.5f - ago / (2f * hj);
                if (u >= 0.5f) return rot;
                var a = u < 0.125f ? Quaternion.Slerp(Quaternion.identity, mid, Mathf.Sin(u * Mathf.PI * 4f)) : Quaternion.Slerp(mid, end, Mathf.Sin((u - 0.125f) * Mathf.PI * 2f));
                if (!normal) return rot = a;
                head.y = Mathf.Lerp(head.y, c.y, 0.8f);
                return rot = Quaternion.Lerp(a, Quaternion.LookRotation((c - head).normalized, rot * Vector3.up), u * 2f);
            }
        }

        /// <summary>
        /// 照遊戲的 NoteCutter 判定: 每一幀用劍掃過的長方形和方塊的大碰撞盒 (0.8x0.5x1.0, 點塊 0.8x0.8x1.0, 往後 0.25) / 小碰撞盒 (0.35 立方) 做重疊測試, 左劍先.
        /// 碰到大盒而且 方向在 ±60° 內 (點塊不看)、劍速 > 2、手對 → 好切; 碰到小盒但不符合 → 切錯.
        /// 方塊每一幀的位置和朝向只和頭有關, 建構時先算好, 之後改手的動作可以反覆模擬.
        /// </summary>
        public sealed class Judge
        {
            struct Pose { public Vector3 c, f, up, rx; }
            const float ReachZ = 3.1f;     // 方塊中心比這個 (加上頭的 z) 還遠時, 劍不可能碰到
            readonly MotionFrames m; readonly List<NoteData> notes; readonly bool noArrows;
            readonly int[] first; readonly Pose[][] poses;

            public Judge(MotionFrames m, List<NoteData> notes, float njs, float hj, bool noArrows)
            {
                this.m = m; this.notes = notes; this.noArrows = noArrows;
                first = new int[notes.Count]; poses = new Pose[notes.Count][];
                float ahead = Mathf.Min(hj, (ReachZ - NoteZ) / Mathf.Max(1f, njs));
                for (int i = 0; i < notes.Count; i++)
                {
                    var n = notes[i];
                    int k0 = Mathf.Max(1, Mathf.CeilToInt((n.time - ahead - m.t0) / m.dt));
                    int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((n.time + 0.15f - m.t0) / m.dt));
                    var ps = new Pose[Mathf.Max(0, k1 - k0 + 1)];
                    var spin = new NoteSpin(n, Dir(n), hj);
                    for (int k = Mathf.Max(0, Mathf.CeilToInt((n.time - hj - m.t0) / m.dt)); k <= k1; k++)
                    {
                        float t = m.t0 + k * m.dt;
                        Vector3 c = ObjectPos(n, t, njs, hj, m.headPos[k].z);
                        Quaternion q = spin.Step(n.time - t, c, m.headPos[k]);
                        if (k >= k0) ps[k - k0] = new Pose { c = c, f = q * Vector3.forward, up = q * Vector3.up, rx = q * Vector3.right };
                    }
                    first[i] = k0; poses[i] = ps;
                }
            }

            int Dir(NoteData n) => noArrows ? 8 : Mathf.Clamp((int)n.cutDirection, 0, 8);

            public List<NoteSim> Simulate() => Simulate(new Blade(m.leftPos, m.leftRot, m.t0, m.dt), new Blade(m.rightPos, m.rightRot, m.t0, m.dt));

            public List<NoteSim> Simulate(Blade left, Blade right)
            {
                var res = new List<NoteSim>(notes.Count);
                for (int i = 0; i < notes.Count; i++)
                {
                    var n = notes[i]; var ps = poses[i];
                    var r = new NoteSim { note = n, res = CutResult.Miss, hand = -1, frame = -1 };
                    int want = n.colorType == ColorType.ColorA ? 0 : 1;
                    bool dot = Dir(n) == 8;
                    for (int j = 0; j < ps.Length && r.frame < 0; j++)
                    {
                        int k = first[i] + j; var p = ps[j];
                        for (int h = 0; h < 2; h++)
                        {
                            var b = h == 0 ? left : right;
                            // 離太遠, 不可能碰到: 半根劍 0.5 + 碰撞盒最遠的角 1.01 + 這一幀掃過的寬度
                            Vector3 mid = b.Mid(k), pm = b.Mid(k - 1);
                            float far = 1.51f + (mid - pm).magnitude;
                            if ((mid - p.c).sqrMagnitude > far * far) continue;
                            RectBox(b.top[k], b.bot[k], pm, out Vector3 rc, out Vector3 ru, out Vector3 rv, out Vector3 rn, out float hu, out float hv);
                            bool big = Overlap(rc, ru, rv, rn, hu, hv, p.c - 0.25f * p.f, p.rx, p.up, p.f, 0.4f, dot ? 0.4f : 0.25f, 0.5f);
                            bool small = Overlap(rc, ru, rv, rn, hu, hv, p.c, p.rx, p.up, p.f, 0.175f, 0.175f, 0.175f);
                            if (!big && !small) continue;
                            Vector3 cv = b.top[k] - b.top[k - 1];
                            float vx = Vector3.Dot(cv, p.rx), vy = Vector3.Dot(cv, p.up), vz = Vector3.Dot(cv, p.f);
                            bool along = Mathf.Abs(vz) > Mathf.Abs(vx) * 10f && Mathf.Abs(vz) > Mathf.Abs(vy) * 10f;
                            float dev = along ? 90f : Mathf.Atan2(vy, vx) * Mathf.Rad2Deg + 90f;
                            if (dev > 180f) dev -= 360f;
                            bool dirOk = dot || (!along && dev > -60f && dev < 60f);
                            bool ok = dirOk && b.spd[k] > 2f && h == want;
                            if (!small && !ok) continue;
                            r.hand = h; r.time = m.t0 + k * m.dt; r.frame = k; r.pos = p.c; r.forward = p.f; r.dirDev = dev;
                            r.res = ok ? CutResult.Good : CutResult.Bad;
                            if (!ok) r.why = h != want ? "saber" : !dirOk ? $"dir {dev:F0}°" : "speed";
                            break;
                        }
                    }
                    res.Add(r);
                }
                return res;
            }
        }

        static void RectBox(Vector3 top, Vector3 bot, Vector3 pm, out Vector3 c, out Vector3 u, out Vector3 v, out Vector3 n, out float hu, out float hv)
        {
            u = top - bot; float len = u.magnitude; u /= len; hu = len * 0.5f;
            n = Vector3.Cross(bot - pm, top - pm);
            if (n.sqrMagnitude < 1e-10f)
            {
                v = Vector3.Cross(u, Vector3.forward); if (v.sqrMagnitude < 1e-8f) v = Vector3.Cross(u, Vector3.up);
                v.Normalize(); n = Vector3.Cross(u, v); hv = 0f; c = (top + bot) * 0.5f; return;
            }
            n.Normalize(); v = Vector3.Cross(u, n);
            float w = Mathf.Abs(Vector3.Dot(pm - top, v)); hv = w * 0.5f;
            c = (top + bot) * 0.5f - v * hv;
        }

        // 分離軸測試: 長方形 (軸 a0 a1, 半長 h0 h1, 法線 a2, 沒有厚度) vs 方塊的碰撞盒 (軸 b0 b1 b2, 半長 e0 e1 e2)
        static bool Overlap(Vector3 ca, Vector3 a0, Vector3 a1, Vector3 a2, float h0, float h1, Vector3 cb, Vector3 b0, Vector3 b1, Vector3 b2, float e0, float e1, float e2)
        {
            const float E = 1e-6f;
            Vector3 d = cb - ca;
            float t0 = Vector3.Dot(d, a0), t1 = Vector3.Dot(d, a1), t2 = Vector3.Dot(d, a2);
            float r00 = Vector3.Dot(a0, b0), r01 = Vector3.Dot(a0, b1), r02 = Vector3.Dot(a0, b2);
            float r10 = Vector3.Dot(a1, b0), r11 = Vector3.Dot(a1, b1), r12 = Vector3.Dot(a1, b2);
            float r20 = Vector3.Dot(a2, b0), r21 = Vector3.Dot(a2, b1), r22 = Vector3.Dot(a2, b2);
            float s00 = Math.Abs(r00) + E, s01 = Math.Abs(r01) + E, s02 = Math.Abs(r02) + E;
            float s10 = Math.Abs(r10) + E, s11 = Math.Abs(r11) + E, s12 = Math.Abs(r12) + E;
            float s20 = Math.Abs(r20) + E, s21 = Math.Abs(r21) + E, s22 = Math.Abs(r22) + E;
            if (Math.Abs(t0) > h0 + e0 * s00 + e1 * s01 + e2 * s02) return false;
            if (Math.Abs(t1) > h1 + e0 * s10 + e1 * s11 + e2 * s12) return false;
            if (Math.Abs(t2) > e0 * s20 + e1 * s21 + e2 * s22) return false;
            if (Math.Abs(t0 * r00 + t1 * r10 + t2 * r20) > e0 + h0 * s00 + h1 * s10) return false;
            if (Math.Abs(t0 * r01 + t1 * r11 + t2 * r21) > e1 + h0 * s01 + h1 * s11) return false;
            if (Math.Abs(t0 * r02 + t1 * r12 + t2 * r22) > e2 + h0 * s02 + h1 * s12) return false;
            if (Math.Abs(t2 * r10 - t1 * r20) > h1 * s20 + e1 * s02 + e2 * s01) return false;
            if (Math.Abs(t2 * r11 - t1 * r21) > h1 * s21 + e0 * s02 + e2 * s00) return false;
            if (Math.Abs(t2 * r12 - t1 * r22) > h1 * s22 + e0 * s01 + e1 * s00) return false;
            if (Math.Abs(t0 * r20 - t2 * r00) > h0 * s20 + e1 * s12 + e2 * s11) return false;
            if (Math.Abs(t0 * r21 - t2 * r01) > h0 * s21 + e0 * s12 + e2 * s10) return false;
            if (Math.Abs(t0 * r22 - t2 * r02) > h0 * s22 + e0 * s11 + e1 * s10) return false;
            if (Math.Abs(t1 * r00 - t0 * r10) > h0 * s10 + h1 * s00 + e1 * s22 + e2 * s21) return false;
            if (Math.Abs(t1 * r01 - t0 * r11) > h0 * s11 + h1 * s01 + e0 * s22 + e2 * s20) return false;
            if (Math.Abs(t1 * r02 - t0 * r12) > h0 * s12 + h1 * s02 + e0 * s21 + e1 * s20) return false;
            return true;
        }

        // ================= 一刀的分數: 照遊戲的 SaberSwingRatingCounter =================
        public struct CutEval
        {
            public float dist;            // 切面離方塊中心 (米, 有正負)
            public float before, after;   // 前揮 / 後揮 (1 = 滿; 沒有截到 1, 可以看多了多少)
            public int planeFrame;        // 劍尖穿過方塊那一面的幀 (-1 = 沒有穿過)
        }

        static float NormalRating(float nd) => 1f - Mathf.Clamp01((nd - 75f) / 15f);

        // 前揮: 從第 j 幀往前 0.4 秒, 每一幀轉的角度照 "那一幀的面和第 j 幀的面差幾度" 打折 (75° 開始, 90° 就停), 100° 滿
        static float BeforeRating(Blade b, int j, float first)
        {
            float sum = first / 100f, te = b.Time(j), t = te; int i = j;
            while (te - t < 0.4f && i > 1)
            {
                i--;
                float nd = Vector3.Angle(b.nrm[i], b.nrm[j]);
                if (nd > 90f) break;
                sum += b.ang[i] * NormalRating(nd) / 100f;
                t = b.Time(i);
            }
            return sum;
        }

        /// <summary>
        /// 第 k 幀切到方塊 (中心 c, 朝向 noteForward) 的分數資料. 遊戲的規則: 劍尖穿過方塊 (垂直刀路的那一面) 之前算前揮, 之後算後揮;
        /// 後揮看的是和切到那一幀的面差幾度, 60° 滿, 最多算到穿過後 0.4 秒
        /// </summary>
        public static CutEval EvalCut(Blade b, int k, Vector3 c, Vector3 noteForward)
        {
            var e = new CutEval { dist = b.PlaneDist(k, c), before = BeforeRating(b, k, b.ang[k]), planeFrame = -1 };
            Vector3 nc = b.nrm[k], pn = Vector3.Cross(nc, noteForward);
            float tc = b.Time(k);
            for (int j = k; j < b.n; j++)
            {
                if (b.Time(j) - tc > 0.4f) break;
                if (e.planeFrame < 0)
                {
                    float s0 = Vector3.Dot(b.top[j - 1] - c, pn), s1 = Vector3.Dot(b.top[j] - c, pn);
                    if (s0 > 0f != s1 > 0f)
                    {
                        Vector3 cut = Vector3.LerpUnclamped(b.top[j - 1], b.top[j], s0 / (s0 - s1)) - (b.bot[j - 1] + b.bot[j]) * 0.5f;
                        e.before = BeforeRating(b, j, Vector3.Angle(cut, b.top[j - 1] - b.bot[j - 1]));
                        e.after = Vector3.Angle(cut, b.top[j] - b.bot[j]) / 60f;
                        e.planeFrame = j; tc = b.Time(j);
                        continue;
                    }
                }
                float nd = Vector3.Angle(b.nrm[j], nc);
                if (nd > 90f) break;
                e.after += b.ang[j] * NormalRating(nd) / 60f;
            }
            return e;
        }

        /// <summary>debug: 這隻手在 [note.time + a, note.time + b] 之間掃過的區域離方塊中心最近多少、在哪個時間 (ms)</summary>
        public static (float dist, float ms) Closest(MotionFrames m, NoteData n, int h, float a, float b, float njs, float hj)
        {
            int k0 = Mathf.Max(1, Mathf.CeilToInt((n.time + a - m.t0) / m.dt)), k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((n.time + b - m.t0) / m.dt));
            float best = 9f; int bk = k0;
            for (int k = k0; k <= k1; k++)
            {
                float d = SweepDist(ObjectPos(n, m.t0 + k * m.dt, njs, hj, m.headPos[k].z), Top(m, h, k), Bot(m, h, k), (Top(m, h, k - 1) + Bot(m, h, k - 1)) * 0.5f);
                if (d < best) { best = d; bk = k; }
            }
            return (best, (m.t0 + bk * m.dt - n.time) * 1000f);
        }
    }
}
