using System;
using System.Collections.Generic;
using System.Linq;

namespace BotPlay.Core
{
    /// <summary>
    /// 頭部晃動 (SwayStyle) 和手部細小抖動 (JitterStyle) 的統計.
    /// 第 1 輪: 頭 ~ 手 的線性關係 (揮刀時身體跟著動) + 手部抖動 vs 速度.
    /// 第 2 輪: 用第 1 輪的關係扣掉跟著揮刀的部分, 剩下的就是頭自己的隨機晃動, 每個頻段量一個幅度.
    /// </summary>
    public static partial class ModelTrainer
    {
        const int MinSwayReplays = 8;

        sealed class MotionNoiseAcc
        {
            public const double FS = 90.0;                               // 分析取樣率 (回放 72~120 Hz 都重取樣到這個)
            static readonly double[] ResBands = { 0.01, 0.3, 1.5, 5, 15 };
            const double BandLo = 0.3, BandHi = 8, LagStep = 1.0 / 30; const int LagN = 6;
            const double JitLo = 15, JitHi = 40, SpeedLp = 3, Win = 0.2; const int SpeedBins = 10;
            static int NL => 2 * LagN + 1;
            static int NF => 6 * NL;

            readonly double[,] xtx = new double[NF, NF];
            readonly double[,] xty = new double[NF, 6];
            int kernelReplays;
            double[,] W;   // NF x 6
            readonly List<double[]> resid = new List<double[]>();   // 每份回放 [輸出 6 * 頻段]
            readonly double[] explSS = new double[6], totSS = new double[6];
            readonly List<(double v, double r)>[] posPts = { new List<(double, double)>(), new List<(double, double)>() };
            readonly List<(double v, double r)>[] rotPts = Enumerable.Range(0, 6).Select(_ => new List<(double, double)>()).ToList().ToArray();
            int jitterReplays;

            sealed class Grid
            {
                public int n;
                public double[][] head = new double[6][];   // x y z (mm) 偏航 俯仰 側傾 (度)
                public double[][] hand = new double[6][];   // 左 xyz, 右 xyz (mm)
                public V3[][] f = new V3[2][], r = new V3[2][];   // 手柄的前 / 右方向
            }

            static Grid Resample(Frames fr, BsorReplay rep)
            {
                var notes = rep.notes?.Where(x => x.type == 0).Select(x => (double)x.time).ToList();
                if (notes == null || notes.Count < 50) return null;
                double t0 = Math.Max(fr.t[0], notes.Min() - 0.5), t1 = Math.Min(fr.t[fr.t.Length - 1], notes.Max() + 0.3);
                int n = (int)((t1 - t0) * FS);
                if (n < (int)(20 * FS)) return null;
                var g = new Grid { n = n };
                for (int c = 0; c < 6; c++) { g.head[c] = new double[n]; g.hand[c] = new double[n]; }
                for (int h = 0; h < 2; h++) { g.f[h] = new V3[n]; g.r[h] = new V3[n]; }
                var X = new V3(1, 0, 0);
                double prevYaw = 0, yawOff = 0;
                int j = 0;
                for (int k = 0; k < n; k++)
                {
                    double tt = t0 + k / FS;
                    while (j + 2 < fr.t.Length && fr.t[j + 1] <= tt) j++;
                    double u = Clamp((tt - fr.t[j]) / Math.Max(1e-6, fr.t[j + 1] - fr.t[j]), 0, 1);
                    V3 L(V3 a, V3 b) => a + (b - a) * u;
                    var hp = L(fr.headPos[j], fr.headPos[j + 1]) * 1000;
                    V3 hf = L(fr.headRot[j].Rotate(V3.Z), fr.headRot[j + 1].Rotate(V3.Z)).Normalized();
                    V3 hr = L(fr.headRot[j].Rotate(X), fr.headRot[j + 1].Rotate(X)).Normalized();
                    double yaw = Math.Atan2(hf.x, hf.z) * Rad2Deg;
                    if (k > 0) { double d = yaw - prevYaw; if (d > 180) yawOff -= 360; else if (d < -180) yawOff += 360; }
                    prevYaw = yaw;
                    g.head[0][k] = hp.x; g.head[1][k] = hp.y; g.head[2][k] = hp.z;
                    g.head[3][k] = yaw + yawOff;
                    g.head[4][k] = Math.Asin(Clamp(-hf.y, -1, 1)) * Rad2Deg;
                    g.head[5][k] = Math.Asin(Clamp(hr.y, -1, 1)) * Rad2Deg;
                    for (int h = 0; h < 2; h++)
                    {
                        var p = L(fr.pos[h][j], fr.pos[h][j + 1]) * 1000;
                        g.hand[h * 3][k] = p.x; g.hand[h * 3 + 1][k] = p.y; g.hand[h * 3 + 2][k] = p.z;
                        g.f[h][k] = L(fr.fwd[h][j], fr.fwd[h][j + 1]).Normalized();
                        g.r[h][k] = L(fr.rot[h][j].Rotate(X), fr.rot[h][j + 1].Rotate(X)).Normalized();
                    }
                }
                return g;
            }

            static double[][] Band(double[][] x, double lo, double hi) => x.Select(c => SignalFilter.BandPass(c, lo, hi, FS)).ToArray();

            static int LagSamples => (int)Math.Round(LagStep * FS);

            static void Features(double[][] hb, int k, int n, double[] row)
            {
                int ls = LagSamples;
                for (int c = 0; c < 6; c++)
                    for (int l = 0; l < NL; l++)
                    {
                        int i = k - (l - LagN) * ls;
                        i = i < 0 ? 0 : i >= n ? n - 1 : i;
                        row[c * NL + l] = hb[c][i];
                    }
            }

            // ---------- 第 1 輪 ----------
            public void Add(Frames fr, BsorReplay rep)
            {
                var g = Resample(fr, rep);
                if (g == null) return;
                if (!rep.leftHanded)
                {
                    var yb = Band(g.head, BandLo, BandHi); var hb = Band(g.hand, BandLo, BandHi);
                    var row = new double[NF];
                    int edge = (int)FS;
                    for (int k = edge; k < g.n - edge; k++)
                    {
                        Features(hb, k, g.n, row);
                        for (int a = 0; a < NF; a++)
                        {
                            double ra = row[a]; if (ra == 0) continue;
                            for (int b = a; b < NF; b++) xtx[a, b] += ra * row[b];
                            for (int o = 0; o < 6; o++) xty[a, o] += ra * yb[o][k];
                        }
                    }
                    kernelReplays++;
                }
                AddJitter(g);
            }

            void AddJitter(Grid g)
            {
                int n = g.n, w = (int)Math.Round(Win * FS), nw = n / w;
                if (nw < SpeedBins * 3) return;
                for (int h = 0; h < 2; h++)
                {
                    // 位置抖動 + 手柄速度
                    var jp = Enumerable.Range(0, 3).Select(a => SignalFilter.BandPass(g.hand[h * 3 + a], JitLo, JitHi, FS)).ToArray();
                    var sp = new double[n];
                    for (int k = 1; k < n; k++)
                    {
                        double dx = g.hand[h * 3][k] - g.hand[h * 3][k - 1], dy = g.hand[h * 3 + 1][k] - g.hand[h * 3 + 1][k - 1], dz = g.hand[h * 3 + 2][k] - g.hand[h * 3 + 2][k - 1];
                        sp[k] = Math.Sqrt(dx * dx + dy * dy + dz * dz) * FS / 1000;   // m/s
                    }
                    sp[0] = sp[Math.Min(1, n - 1)];
                    sp = SignalFilter.LowPass(sp, SpeedLp, FS);

                    // 旋轉抖動: 相對 15 Hz 低通後的平滑姿態的小轉角 (手柄自己的軸), 再帶通
                    var F = g.f[h]; var R = g.r[h];
                    var fs = Enumerable.Range(0, 3).Select(a => SignalFilter.LowPass(F.Select(v => a == 0 ? v.x : a == 1 ? v.y : v.z).ToArray(), JitLo, FS)).ToArray();
                    var rs = Enumerable.Range(0, 3).Select(a => SignalFilter.LowPass(R.Select(v => a == 0 ? v.x : a == 1 ? v.y : v.z).ToArray(), JitLo, FS)).ToArray();
                    var om = new double[3][]; for (int a = 0; a < 3; a++) om[a] = new double[n];
                    var aw = new double[n];
                    for (int k = 0; k < n; k++)
                    {
                        var Fs = new V3(fs[0][k], fs[1][k], fs[2][k]).Normalized();
                        var Xs = new V3(rs[0][k], rs[1][k], rs[2][k]);
                        var Ys = V3.Cross(Fs, Xs).Normalized(); Xs = V3.Cross(Ys, Fs);
                        om[0][k] = -V3.Dot(F[k], Ys) * Rad2Deg;
                        om[1][k] = V3.Dot(F[k], Xs) * Rad2Deg;
                        om[2][k] = V3.Dot(R[k], Ys) * Rad2Deg;
                        if (k > 0) aw[k] = AngSpeed(F[k - 1], R[k - 1], F[k], R[k]) * FS;
                    }
                    aw[0] = aw[Math.Min(1, n - 1)];
                    aw = SignalFilter.LowPass(aw, SpeedLp, FS);
                    var jr = om.Select(c => SignalFilter.BandPass(c, 0, JitHi, FS)).ToArray();

                    // 0.2 秒一窗: 均方根 vs 平均速度; 再按速度分 10 組取中位 (追蹤跳掉的窗不影響)
                    var wv = new double[nw]; var wp = new double[nw]; var ww = new double[nw]; var wr = new double[3][];
                    for (int a = 0; a < 3; a++) wr[a] = new double[nw];
                    for (int q = 0; q < nw; q++)
                    {
                        double sv = 0, sw = 0, spp = 0; var sr = new double[3];
                        for (int k = q * w; k < (q + 1) * w; k++)
                        {
                            sv += sp[k]; sw += aw[k];
                            spp += jp[0][k] * jp[0][k] + jp[1][k] * jp[1][k] + jp[2][k] * jp[2][k];
                            for (int a = 0; a < 3; a++) sr[a] += jr[a][k] * jr[a][k];
                        }
                        wv[q] = sv / w; ww[q] = sw / w; wp[q] = Math.Sqrt(spp / (3 * w));
                        for (int a = 0; a < 3; a++) wr[a][q] = Math.Sqrt(sr[a] / w);
                    }
                    posPts[h].AddRange(BinMedians(wv, wp));
                    for (int a = 0; a < 3; a++) rotPts[h * 3 + a].AddRange(BinMedians(ww, wr[a]));
                }
                jitterReplays++;
            }

            /// <summary>同一隻手三個軸的速度分組不完全一樣: 都換到第一個軸的速度表上</summary>
            static float[] JitterStyle_Resample((float[] xs, float[] ys) t, float[] at) => at.Select(x => JitterStyle.Lookup(t.xs, t.ys, x)).ToArray();

            /// <summary>兩個姿態 (前 / 右方向) 之間的轉角 (度)</summary>
            static double AngSpeed(V3 f0, V3 r0, V3 f1, V3 r1)
            {
                var y0 = V3.Cross(f0, r0).Normalized();
                double ox = -V3.Dot(f1, y0), oy = V3.Dot(f1, r0), oz = V3.Dot(r1, y0);
                return Math.Asin(Math.Min(1, Math.Sqrt(ox * ox + oy * oy + oz * oz))) * Rad2Deg;
            }

            static IEnumerable<(double, double)> BinMedians(double[] x, double[] y)
            {
                var idx = Enumerable.Range(0, x.Length).OrderBy(i => x[i]).ToArray();
                for (int b = 0; b < SpeedBins; b++)
                {
                    int a = b * idx.Length / SpeedBins, e = (b + 1) * idx.Length / SpeedBins;
                    if (e - a < 3) continue;
                    var xs = idx.Skip(a).Take(e - a).Select(i => x[i]).ToList();
                    var ys = idx.Skip(a).Take(e - a).Select(i => y[i]).ToList();
                    yield return (Pct(xs, 0.5), Pct(ys, 0.5));
                }
            }

            public bool SolveKernel()
            {
                if (kernelReplays < MinSwayReplays) return false;
                var A = new double[NF, NF];
                double tr = 0;
                for (int a = 0; a < NF; a++) { for (int b = a; b < NF; b++) A[a, b] = A[b, a] = xtx[a, b]; tr += xtx[a, a]; }
                double lam = 1e-3 * tr / NF;
                for (int a = 0; a < NF; a++) A[a, a] += lam;
                W = SolveLS(A, xty, NF, 6);
                return true;
            }

            // ---------- 第 2 輪 ----------
            public void AddResidual(Frames fr, BsorReplay rep)
            {
                if (W == null || rep.leftHanded) return;
                var g = Resample(fr, rep);
                if (g == null) return;
                var hb = Band(g.hand, BandLo, BandHi);
                var row = new double[NF];
                var res = new double[6][];
                for (int o = 0; o < 6; o++)
                {
                    double m = g.head[o].Average();
                    res[o] = g.head[o].Select(v => v - m).ToArray();
                }
                var pred = new double[6][]; for (int o = 0; o < 6; o++) pred[o] = new double[g.n];
                for (int k = 0; k < g.n; k++)
                {
                    Features(hb, k, g.n, row);
                    for (int o = 0; o < 6; o++)
                    {
                        double s = 0; for (int a = 0; a < NF; a++) s += row[a] * W[a, o];
                        pred[o][k] = s; res[o][k] -= s;
                    }
                }
                var yb = Band(g.head, BandLo, BandHi);
                int edge = (int)FS;
                for (int o = 0; o < 6; o++)
                    for (int k = edge; k < g.n - edge; k++) { double e = yb[o][k] - pred[o][k]; explSS[o] += e * e; totSS[o] += yb[o][k] * yb[o][k]; }
                int nb = ResBands.Length - 1;
                var r = new double[6 * nb];
                for (int o = 0; o < 6; o++)
                    for (int b = 0; b < nb; b++)
                        {
                        // 一般的均方根 (不用穩健標準差: 真人偶爾的大動作是晃動的一部分, 穩健統計會把它當雜訊丟掉, 晃動就偏小)
                        var bp = SignalFilter.BandPass(res[o], ResBands[b], ResBands[b + 1], FS);
                        double ss = 0; int cnt = 0;
                        for (int k = edge; k < g.n - edge; k++) { ss += bp[k] * bp[k]; cnt++; }
                        r[o * nb + b] = cnt > 0 ? Math.Sqrt(ss / cnt) : 0;
                    }
                resid.Add(r);
            }

            public (SwayStyle sway, JitterStyle jitter) Solve(Action<string> log)
            {
                SwayStyle sway = null;
                if (W != null && resid.Count >= MinSwayReplays)
                {
                    int nb = ResBands.Length - 1;
                    sway = new SwayStyle
                    {
                        replays = resid.Count, bandLo = (float)BandLo, bandHi = (float)BandHi, lagStep = (float)LagStep, lagCount = LagN,
                        kernel = new float[6 * NF],
                        bands = ResBands.Select(x => (float)x).ToArray(),
                        residual = Enumerable.Range(0, 6 * nb).Select(i => (float)Pct(resid.Select(r => r[i]).ToList(), 0.5)).ToArray(),
                        explained = Enumerable.Range(0, 6).Select(o => totSS[o] > 0 ? (float)Clamp(1 - explSS[o] / totSS[o], 0, 1) : 0f).ToArray(),
                    };
                    for (int o = 0; o < 6; o++) for (int a = 0; a < NF; a++) sway.kernel[o * NF + a] = (float)W[a, o];
                    string R(int o) => string.Join("/", Enumerable.Range(0, nb).Select(b => sway.residual[o * nb + b].ToString("0.0")));
                    log?.Invoke($"頭部晃動: {resid.Count} 份, 跟著揮刀的比例 左右 {sway.explained[0]:P0} 上下 {sway.explained[1]:P0} 前後 {sway.explained[2]:P0} 偏航 {sway.explained[3]:P0} 俯仰 {sway.explained[4]:P0} 側傾 {sway.explained[5]:P0}; " +
                                $"其餘隨機晃動 (mm) 左右 {R(0)} 上下 {R(1)} 前後 {R(2)}, (度) 偏航 {R(3)} 俯仰 {R(4)} 側傾 {R(5)}");
                }
                else log?.Invoke($"頭部晃動樣本 {resid.Count} 份, 不夠 ({MinSwayReplays}), 用預設");

                JitterStyle jit = null;
                if (jitterReplays >= MinSwayReplays)
                {
                    // 全部回放的 (速度, 均方根) 點按速度分 12 組, 每組取中位 -> 查表
                    (float[] xs, float[] ys) Table(List<(double v, double r)> p)
                    {
                        var o = p.OrderBy(q => q.v).ToList(); const int nb = 12;
                        var xs = new List<float>(); var ys = new List<float>();
                        for (int k = 0; k < nb; k++)
                        {
                            int a0 = k * o.Count / nb, a1 = (k + 1) * o.Count / nb; if (a1 - a0 < 3) continue;
                            var seg = o.Skip(a0).Take(a1 - a0).ToList();
                            float x = (float)Pct(seg.Select(q => q.v).ToList(), 0.5), y = (float)Pct(seg.Select(q => q.r).ToList(), 0.5);
                            if (xs.Count > 0 && x <= xs[xs.Count - 1]) continue;
                            xs.Add(x); ys.Add(y);
                        }
                        return (xs.ToArray(), ys.ToArray());
                    }
                    var pt = posPts.Select(Table).ToArray(); var rt = rotPts.Select(Table).ToArray();
                    jit = new JitterStyle
                    {
                        replays = jitterReplays, lo = (float)JitLo, hi = (float)JitHi,
                        posSpeed = pt.Select(x => x.xs).ToArray(), posRms = pt.Select(x => x.ys).ToArray(),
                        rotSpeed = new[] { rt[0].xs, rt[3].xs },
                        rotRms = Enumerable.Range(0, 6).Select(i => JitterStyle_Resample(rt[i], i < 3 ? rt[0].xs : rt[3].xs)).ToArray(),
                    };
                    string P(int h, float v) => JitterStyle.Lookup(jit.posSpeed[h], jit.posRms[h], v).ToString("0.00");
                    string Q(int h, float w) => string.Join("/", Enumerable.Range(0, 3).Select(a => JitterStyle.Lookup(jit.rotSpeed[h], jit.rotRms[h * 3 + a], w).ToString("0.00")));
                    log?.Invoke($"手部抖動: {jitterReplays} 份, 位置 (0.3 / 1 / 3 m/s) 左 {P(0, 0.3f)}/{P(0, 1)}/{P(0, 3)} 右 {P(1, 0.3f)}/{P(1, 1)}/{P(1, 3)} mm, " +
                                $"轉動 (100 / 1000°/s) 左 {Q(0, 100)} ; {Q(0, 1000)} 右 {Q(1, 100)} ; {Q(1, 1000)}°");
                }
                else log?.Invoke($"手部抖動樣本 {jitterReplays} 份, 不夠 ({MinSwayReplays}), 不加");
                return (sway, jit);
            }
        }
    }
}
