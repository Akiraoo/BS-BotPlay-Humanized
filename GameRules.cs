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
    ///  方塊在半跳時: 深度 0.90, 高度 [0.85, 1.4, 1.9] + clamp((身高 - 1.8) / 2, -0.2, 0.6), 之前沿拋物線從 [0.25, 0.85, 1.45] 跳上來.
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

        /// <summary>方塊 / 炸彈在歌曲時間 t 的位置 (njs: 方塊速度, hj: 半跳時間 = 反應時間)</summary>
        public static Vector3 ObjectPos(NoteData n, float t, float njs, float hj)
        {
            Vector2 g = BotPlayMath.NoteGrid(n);
            float dt = n.time - t;
            float yh = LayerLerp(High, g.y) + JumpOffsetY, y0 = LayerLerp(Start, g.y);
            float grav = hj > 0.01f ? 2f * (yh - y0) / (hj * hj) : 0f;
            return new Vector3((g.x - 1.5f) * 0.6f, yh - 0.5f * grav * dt * dt, NoteZ + njs * dt);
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
                            Vector3 c = ObjectPos(b, t, njs, hj);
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
                        float d = SweepDist(ObjectPos(tgt.n, m.t0 + k * m.dt, njs, hj), top, bot, pm);
                        if (d < worst) { worst = d; wk = k; }
                    }
                    Plugin.Log?.Debug($"[GameRules] 躲別隻手的方塊 t={tgt.n.time:F2} 手 {tgt.hand}: 最近 {worst * 100f:F0} cm @ {(m.t0 + wk * m.dt - tgt.n.time) * 1000f:F0} ms");
                }
            return pushes;
        }

        /// <summary>照遊戲判定算會撞到幾顆炸彈 (clear 以內算撞到); minDist = 全部炸彈裡最近的距離</summary>
        public static int CountBombHits(MotionFrames m, List<NoteData> bombs, float njs, float hj, float clear, out float minDist)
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
                        best = Mathf.Min(best, SweepDist(ObjectPos(b, t, njs, hj), top, bot, pm));
                    }
                }
                if (best < clear) hits++;
                minDist = Mathf.Min(minDist, best);
            }
            return hits;
        }

        // ================= 方塊: 照遊戲判定模擬每顆有沒有好好被切到 =================
        public static bool NoteCheck = true;
        public enum CutResult { Good, Bad, Miss }
        public struct NoteSim { public NoteData note; public CutResult res; public int hand; public float time; public string why; }
        static readonly float[] RollDeg = { 180f, 0f, -90f, 90f, -135f, 135f, -45f, 45f, 0f };

        static Vector3 Top(MotionFrames m, int h, int k) => (h == 0 ? m.leftPos : m.rightPos)[k] + (h == 0 ? m.leftRot : m.rightRot)[k] * Vector3.forward * BladeLen;
        static Vector3 Bot(MotionFrames m, int h, int k) => (h == 0 ? m.leftPos : m.rightPos)[k];

        /// <summary>
        /// 照遊戲的 NoteCutter 模擬: 每一幀用劍掃過的長方形和方塊的大碰撞盒 (0.8x0.5x1.0, 往後 0.25) / 小碰撞盒 (0.35 立方) 做重疊測試, 左劍先.
        /// 碰到大盒而且 方向在 ±60° 內 (點塊不看)、劍速 > 2、手對 → 好切; 碰到小盒但不符合 → 切錯. 方塊朝向: 從頭 (高度往方塊拉 0.8) 看過去, 再照箭頭轉.
        /// </summary>
        public static List<NoteSim> SimulateNotes(MotionFrames m, List<NoteData> notes, float njs, float hj, bool noArrows)
        {
            var res = new List<NoteSim>();
            foreach (var n in notes)
            {
                var r = new NoteSim { note = n, res = CutResult.Miss, hand = -1 };
                int k0 = Mathf.Max(1, Mathf.CeilToInt((n.time - 0.35f - m.t0) / m.dt));
                int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((n.time + 0.15f - m.t0) / m.dt));
                int want = n.colorType == ColorType.ColorA ? 0 : 1;
                int cd = noArrows ? 8 : Mathf.Clamp((int)n.cutDirection, 0, 8);
                for (int k = k0; k <= k1 && r.res == CutResult.Miss; k++)
                {
                    float t = m.t0 + k * m.dt;
                    Vector3 c = ObjectPos(n, t, njs, hj);
                    Vector3 hp = m.headPos[k]; hp.y += (c.y - hp.y) * 0.8f;
                    Vector3 f = (c - hp).normalized;
                    float a = RollDeg[cd] * Mathf.Deg2Rad;
                    Vector3 up = new Vector3(-Mathf.Sin(a), Mathf.Cos(a), 0f); up -= f * Vector3.Dot(up, f); up.Normalize();
                    Vector3 rx = Vector3.Cross(up, f);
                    for (int h = 0; h < 2; h++)
                    {
                        Vector3 top = Top(m, h, k), bot = Bot(m, h, k);
                        Vector3 pm = (Top(m, h, k - 1) + Bot(m, h, k - 1)) * 0.5f;
                        RectBox(top, bot, pm, out Vector3 rc, out Vector3 ru, out Vector3 rv, out Vector3 rn, out float hu, out float hv);
                        bool big = Sat(rc, ru, rv, rn, hu, hv, c - 0.25f * f, rx, up, f, 0.4f, 0.25f, 0.5f);
                        bool small = Sat(rc, ru, rv, rn, hu, hv, c, rx, up, f, 0.175f, 0.175f, 0.175f);
                        if (!big && !small) continue;
                        Vector3 cv = top - Top(m, h, k - 1);
                        float spd = cv.magnitude / m.dt;
                        float vx = Vector3.Dot(cv, rx), vy = Vector3.Dot(cv, up), vz = Vector3.Dot(cv, f);
                        bool along = Mathf.Abs(vz) > Mathf.Abs(vx) * 10f && Mathf.Abs(vz) > Mathf.Abs(vy) * 10f;
                        float ang = Mathf.Atan2(vy, vx) * Mathf.Rad2Deg;
                        bool dirOk = cd == 8 || (!along && ang > -150f && ang < -30f);
                        bool ok = dirOk && spd > 2f && h == want;
                        if (big && ok) { r.res = CutResult.Good; r.hand = h; r.time = t; break; }
                        if (small) { r.res = CutResult.Bad; r.hand = h; r.time = t; r.why = h != want ? "saber" : !dirOk ? $"dir {ang + 90f:F0}°" : "speed"; break; }
                    }
                }
                res.Add(r);
            }
            return res;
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

        // 分離軸測試: 長方形 (厚度 0) vs 方塊的碰撞盒
        static bool Sat(Vector3 ca, Vector3 a0, Vector3 a1, Vector3 a2, float h0, float h1, Vector3 cb, Vector3 b0, Vector3 b1, Vector3 b2, float e0, float e1, float e2)
        {
            Vector3 d = cb - ca;
            Vector3[] A = { a0, a1, a2 }, B = { b0, b1, b2 };
            float[] ha = { h0, h1, 0f }, hb = { e0, e1, e2 };
            bool Sep(Vector3 ax)
            {
                float l = ax.magnitude; if (l < 1e-6f) return false; ax /= l;
                float ra = 0f, rb = 0f;
                for (int i = 0; i < 3; i++) { ra += ha[i] * Mathf.Abs(Vector3.Dot(A[i], ax)); rb += hb[i] * Mathf.Abs(Vector3.Dot(B[i], ax)); }
                return Mathf.Abs(Vector3.Dot(d, ax)) > ra + rb;
            }
            for (int i = 0; i < 3; i++) { if (Sep(A[i]) || Sep(B[i])) return false; }
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) if (Sep(Vector3.Cross(A[i], B[j]))) return false;
            return true;
        }

        /// <summary>debug: 這隻手在 [note.time + a, note.time + b] 之間掃過的區域離方塊中心最近多少、在哪個時間 (ms)</summary>
        public static (float dist, float ms) Closest(MotionFrames m, NoteData n, int h, float a, float b, float njs, float hj)
        {
            int k0 = Mathf.Max(1, Mathf.CeilToInt((n.time + a - m.t0) / m.dt)), k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((n.time + b - m.t0) / m.dt));
            float best = 9f; int bk = k0;
            for (int k = k0; k <= k1; k++)
            {
                float d = SweepDist(ObjectPos(n, m.t0 + k * m.dt, njs, hj), Top(m, h, k), Bot(m, h, k), (Top(m, h, k - 1) + Bot(m, h, k - 1)) * 0.5f);
                if (d < best) { best = d; bk = k; }
            }
            return (best, (m.t0 + bk * m.dt - n.time) * 1000f);
        }
    }
}
