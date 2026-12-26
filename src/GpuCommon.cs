using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Topimetro
{
    internal enum Precision { Int8, Float16 }

    internal sealed class GpuInfo
    {
        public string Name;
        public int Index;
        public long Luid { get; set; }  // identidade no Windows
        public Guid Uuid { get; set; }  // identidade no Vulkan, usada no Linux
    }

    /// <summary>Matrizes n x n de teste e a conferência do produto calculado pela GPU.</summary>
    internal sealed unsafe class TestMatrices
    {
        public readonly int N;
        public readonly bool Float16;
        public readonly ulong InBytes, OutBytes;
        private readonly sbyte[] _a, _b;
        private readonly Random _rnd = new Random(11);

        public TestMatrices(Precision prec, int n)
        {
            N = n; Float16 = prec == Precision.Float16;
            ulong cells = (ulong)n * (ulong)n;
            InBytes = cells * (Float16 ? 2u : 1u);
            OutBytes = cells * (Float16 ? 2u : 4u);
            // Entradas inteiras pequenas: a soma cabe com exatidão nas duas precisões.
            _a = new sbyte[n * n]; _b = new sbyte[n * n];
            for (int i = 0; i < _a.Length; i++) { _a[i] = (sbyte)_rnd.Next(-3, 4); _b[i] = (sbyte)_rnd.Next(-3, 4); }
        }

        /// <summary>Operações por multiplicação: n³ MACs, cada um com 2 operações.</summary>
        public double Ops => 2.0 * N * N * N;

        /// <summary>Grava A seguida de B.</summary>
        public void Write(byte* dst) { Fill(dst, _a); Fill(dst + InBytes, _b); }

        /// <summary>B transposta: deixa os elementos de cada coluna vizinhos na memória, como pede o produto escalar.</summary>
        public void WriteTransposedB(byte* dst)
        {
            for (int r = 0; r < N; r++) for (int c = 0; c < N; c++) ((sbyte*)dst)[c * N + r] = _b[r * N + c];
        }

        private void Fill(byte* dst, sbyte[] v)
        {
            ushort[] half = { 0xC200, 0xC000, 0xBC00, 0, 0x3C00, 0x4000, 0x4200 };   // -3..3
            if (Float16) for (int i = 0; i < v.Length; i++) ((ushort*)dst)[i] = half[v[i] + 3];
            else for (int i = 0; i < v.Length; i++) ((sbyte*)dst)[i] = v[i];
        }

        /// <summary>Confere uma amostra do resultado: garante que a conta foi mesmo feita.</summary>
        public void Verify(byte* res, int depth, int repeats)
        {
            // Somas repetidas em FP16 passam da faixa exata e acumulam arredondamento.
            Func<int, double> tolerance = w => !Float16 ? 0 : repeats == 1 ? 1 : 1 + Math.Abs(w) * 0.15;
            for (int t = 0; t < 200; t++)
            {
                int r = _rnd.Next(N), c = _rnd.Next(N), want = 0;
                for (int k = 0; k < depth; k++) want += _a[r * N + k] * _b[k * N + c];
                want *= repeats;
                long at = (long)r * N + c;
                double got = Float16 ? HalfToDouble(((ushort*)res)[at]) : ((int*)res)[at];
                if (!(Math.Abs(got - want) <= tolerance(want)))
                    throw new InvalidOperationException(WrongResult(got, want));
            }
        }

        /// <summary>Refaz em C# a recorrência do pico por produto escalar (ver VulkanShader.GenerateDot).</summary>
        public void VerifyDotPeak(byte* res, bool saturate)
        {
            var b = new uint[8];
            for (int i = 0; i < 8; i++) for (int j = 0; j < 4; j++) b[i] |= (uint)(byte)_b[(i * 4 + j) * N] << (j * 8);
            for (int t = 0; t < 20; t++)
            {
                int x = _rnd.Next(N / 4), y = _rnd.Next(N / 4);
                for (int i = 0; i < 8; i++)
                {
                    uint acc = VulkanShader.DotSeed((uint)x, (uint)y, (uint)i);
                    for (int k = 0; k < MatrixConfig.PeakRepeats * MatrixConfig.DotUnroll; k++)
                    {
                        int sum = 0;
                        for (int j = 0; j < 32; j += 8) sum += (sbyte)(acc >> j) * (sbyte)(b[i] >> j);
                        acc = saturate ? (uint)(int)Math.Max(int.MinValue, Math.Min(int.MaxValue, (long)(int)acc + sum)) : acc + (uint)sum;
                    }
                    uint got = ((uint*)res)[((long)y * (N / 4) + x) * 8 + i];
                    if (got != acc) throw new InvalidOperationException(WrongResult(got, acc));
                }
            }
        }

        private static string WrongResult(double got, double want) =>
            L.T($"A GPU devolveu um resultado incorreto ({got} em vez de {want}).", $"The GPU returned a wrong result ({got} instead of {want}).");

        private static double HalfToDouble(ushort h)
        {
            int e = (h >> 10) & 31, m = h & 1023;
            double v = e == 0 ? m * Math.Pow(2, -24) : e == 31 ? (m == 0 ? double.PositiveInfinity : double.NaN) : (1 + m / 1024.0) * Math.Pow(2, e - 15);
            return (h & 0x8000) != 0 ? -v : v;
        }
    }

    internal static class GpuLoop
    {
        /// <summary>
        /// Lotes de ~100 ms: longos o bastante para diluir o envio, curtos o bastante
        /// para a tela não travar nem o Windows reiniciar o driver.
        /// </summary>
        /// <param name="submit">Executa a multiplicação N vezes e devolve os segundos gastos.</param>
        public static double Measure(Func<int, double> submit, double opsPerRun, double warmSeconds, int samples, double sampleSeconds, Action<double> onSample, CancellationToken ct)
        {
            int batch = 1;
            var warm = Stopwatch.StartNew();
            do
            {
                ct.ThrowIfCancellationRequested();
                double ms = submit(batch) * 1000;
                batch = (int)Math.Max(1, Math.Min(4000, Math.Min(batch * 8.0, batch * 100 / Math.Max(ms, 0.01))));
            } while (warm.Elapsed.TotalSeconds < warmSeconds);

            var result = new List<double>();
            for (int s = 0; s < samples; s++)
            {
                double busy = 0; long runs = 0;
                while (busy < sampleSeconds)
                {
                    ct.ThrowIfCancellationRequested();
                    double t = submit(batch);
                    busy += t;
                    runs += batch;
                    result.Add(batch * opsPerRun / t / 1e12);
                }
                onSample?.Invoke(runs * opsPerRun / busy / 1e12);
            }
            // Mediana dos lotes: uma interrupção isolada do sistema não muda o resultado.
            return Stats.Median(result);
        }
    }
}
