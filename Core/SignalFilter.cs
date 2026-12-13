using System;

namespace BotPlay.Core
{
    /// <summary>
    /// 零相位濾波 (二階 Butterworth, 前後各跑一次, 兩端鏡像延伸).
    /// 訓練器量頭部晃動 / 手部抖動, 生成器合成同樣的晃動, 兩邊用同一套濾波器, 頻段的定義才一致.
    /// </summary>
    public static class SignalFilter
    {
        struct Biquad { public double b0, b1, b2, a1, a2; }

        static Biquad Make(double fc, double fs, bool high)
        {
            double w0 = 2 * Math.PI * fc / fs, c = Math.Cos(w0), alpha = Math.Sin(w0) / (2 * Math.Sqrt(0.5));
            double a0 = 1 + alpha;
            double b0 = high ? (1 + c) / 2 : (1 - c) / 2, b1 = high ? -(1 + c) : 1 - c;
            return new Biquad { b0 = b0 / a0, b1 = b1 / a0, b2 = b0 / a0, a1 = -2 * c / a0, a2 = (1 - alpha) / a0 };
        }

        static void Run(in Biquad q, double[] x)
        {
            // 狀態從第一個值的穩態開始, 避免開頭的跳動
            double x0 = x[0], g = (q.b0 + q.b1 + q.b2) / (1 + q.a1 + q.a2);
            double y0 = double.IsNaN(g) || double.IsInfinity(g) ? 0 : g * x0;
            double z1 = y0 - q.b0 * x0, z2 = q.b2 * x0 - q.a2 * y0;
            for (int i = 0; i < x.Length; i++)
            {
                double xi = x[i], yi = q.b0 * xi + z1;
                z1 = q.b1 * xi - q.a1 * yi + z2;
                z2 = q.b2 * xi - q.a2 * yi;
                x[i] = yi;
            }
        }

        static double[] FiltFilt(double[] x, in Biquad q, int pad)
        {
            int n = x.Length;
            if (n < 4) return (double[])x.Clone();
            pad = Math.Max(1, Math.Min(pad, n - 1));
            var e = new double[n + 2 * pad];
            for (int i = 0; i < pad; i++) e[i] = 2 * x[0] - x[pad - i];
            Array.Copy(x, 0, e, pad, n);
            for (int i = 0; i < pad; i++) e[pad + n + i] = 2 * x[n - 1] - x[n - 2 - i];
            Run(q, e); Array.Reverse(e); Run(q, e); Array.Reverse(e);
            var y = new double[n];
            Array.Copy(e, pad, y, 0, n);
            return y;
        }

        public static double[] LowPass(double[] x, double fc, double fs) =>
            fc >= 0.45 * fs ? (double[])x.Clone() : FiltFilt(x, Make(fc, fs, false), (int)Math.Ceiling(3 * fs / fc));

        public static double[] HighPass(double[] x, double fc, double fs) =>
            fc <= 0 ? (double[])x.Clone() : FiltFilt(x, Make(fc, fs, true), (int)Math.Ceiling(3 * fs / fc));

        /// <summary>帶通 lo~hi Hz (lo &lt;= 0 = 只低通; hi 接近奈奎斯特 = 只高通)</summary>
        public static double[] BandPass(double[] x, double lo, double hi, double fs) => LowPass(HighPass(x, lo, fs), hi, fs);

        /// <summary>穩健標準差 (1.4826 x 中位絕對偏差): 追蹤瞬間跳掉的幾幀不會把整體拉高</summary>
        public static double RobustStd(double[] x)
        {
            if (x.Length == 0) return 0;
            var a = (double[])x.Clone(); Array.Sort(a);
            double m = a[a.Length / 2];
            for (int i = 0; i < a.Length; i++) a[i] = Math.Abs(x[i] - m);
            Array.Sort(a);
            return 1.4826 * a[a.Length / 2];
        }

        /// <summary>
        /// 合成一段頻寬限制的雜訊: 白噪音 -> 帶通 -> 標準差歸一 (= 1). 用固定種子, 同一張譜每次生成結果一樣
        /// </summary>
        public static double[] BandNoise(int n, double lo, double hi, double fs, Random rng)
        {
            var x = new double[n];
            for (int i = 0; i < n; i++)
            {
                double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
                x[i] = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            }
            var y = BandPass(x, lo, hi, fs);
            double s = 0; foreach (var v in y) s += v * v;
            s = Math.Sqrt(s / Math.Max(1, n));
            if (s > 1e-12) for (int i = 0; i < n; i++) y[i] /= s;
            return y;
        }
    }
}
