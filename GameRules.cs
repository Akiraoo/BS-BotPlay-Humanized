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
            var bl = new List<NoteData>(bombs); bl.Sort((a, b) => a.time.CompareTo(b.time));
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
                    foreach (var b in bl)
                    {
                        int k0 = Mathf.Max(1, Mathf.CeilToInt((b.time - window - m.t0) / m.dt));
                        int k1 = Mathf.Min(m.count - 1, Mathf.FloorToInt((b.time - m.t0) / m.dt));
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
                        if (wk < 0 || worst >= BombTarget) continue;
                        // 以手柄為軸, 把劍身往離開炸彈的方向轉 (這一幀和上一幀都會影響掃過的區域, 所以前後幾幀一起轉)
                        Vector3 f = rot[wk] * Vector3.forward, p0 = pos[wk];
                        float along = Mathf.Clamp(Vector3.Dot(wc - p0, f), 0.15f, BladeLen);
                        Vector3 perp = (p0 + f * along) - wc; perp -= f * Vector3.Dot(perp, f);
                        float pd = perp.magnitude;
                        Vector3 away = pd > 1e-4f ? perp / pd : Vector3.Cross(f, Vector3.forward).normalized;
                        float want = pd + (BombTarget - worst) + 0.02f;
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
            return (CountBombHits(m, bombs, njs, hj, BombRadius, out _), pushes);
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
    }
}
