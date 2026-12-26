using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Topimetro
{
    internal enum CpuIsa { None, Avx2, AvxVnni, Avx512Vnni }

    /// <summary>Mede operações INT8 (u8 x s8 acumulado em s32) usando todos os núcleos.</summary>
    internal sealed unsafe class CpuBench
    {
        private const int K4 = 64;          // K = 256 elementos, em grupos de 4
        private const int PanelsA = 4, PanelsB = 16;

        public readonly CpuIsa Isa;
        public readonly string IsaName;
        private readonly int _rows, _vec;   // linhas do bloco e bytes por vetor
        private readonly delegate* unmanaged[Cdecl]<byte*, byte*, long, int*, void> _gemm, _peak;

        private long GemmMacs => (long)_rows * 2 * _vec * K4;      // vec/4 colunas x 4 produtos, 2 vetores
        private const int PeakUnroll = 4;
        private readonly int _peakAcc;

        public CpuBench(CpuIsa? force = null)
        {
            Isa = force ?? Detect();
            IsaName = Isa == CpuIsa.Avx512Vnni ? "AVX-512 VNNI" : Isa == CpuIsa.AvxVnni ? "AVX-VNNI" : Isa == CpuIsa.Avx2 ? "AVX2" : "sem AVX2";
            if (Isa == CpuIsa.None) return;
            _vec = Isa == CpuIsa.Avx512Vnni ? 64 : 32;
            _rows = Isa == CpuIsa.Avx512Vnni ? 12 : Isa == CpuIsa.AvxVnni ? 6 : 4;
            _peakAcc = Isa == CpuIsa.Avx512Vnni ? 24 : Isa == CpuIsa.AvxVnni ? 12 : 6;
            _gemm = (delegate* unmanaged[Cdecl]<byte*, byte*, long, int*, void>)BuildGemm();
            _peak = (delegate* unmanaged[Cdecl]<byte*, byte*, long, int*, void>)BuildPeak();
        }

        // rcx = A (s8, linhas intercaladas de 4 em 4), rdx = B (u8), r8 = grupos, r9 = saída
        private IntPtr BuildGemm()
        {
            bool z = Isa == CpuIsa.Avx512Vnni;
            var a = new Assembler(z);
            int acc = _rows * 2, b0 = acc, b1 = acc + 1, s = acc + 2, tmp = acc + 3, ones = acc + 4;
            a.Prologue();
            for (int i = 0; i < acc; i++) a.Zero(i);
            if (Isa == CpuIsa.Avx2) a.Ones16(ones);
            int top = a.Position;
            a.Load(b0, Assembler.Rdx, 0);
            a.Load(b1, Assembler.Rdx, _vec);
            for (int r = 0; r < _rows; r++)
            {
                if (z)
                {
                    a.DotVnniBroadcast(r * 2, b0, Assembler.Rcx, r * 4);
                    a.DotVnniBroadcast(r * 2 + 1, b1, Assembler.Rcx, r * 4);
                    continue;
                }
                a.Broadcast32(s, Assembler.Rcx, r * 4);
                for (int c = 0; c < 2; c++)
                    if (Isa == CpuIsa.AvxVnni) a.DotVnni(r * 2 + c, b0 + c, s);
                    else a.DotAvx2(r * 2 + c, b0 + c, s, tmp, ones);
            }
            a.AddRcx(_rows * 4);
            a.AddRdx(_vec * 2);
            a.LoopR8(top);
            for (int i = 0; i < acc; i++) a.Store(i, Assembler.R9, i * _vec);
            a.Epilogue();
            return a.Build();
        }

        // Só registradores: o teto aritmético, equivalente ao número de folha de dados.
        private IntPtr BuildPeak()
        {
            var a = new Assembler(Isa == CpuIsa.Avx512Vnni);
            int u = _peakAcc, s = u + 1, ones = u + 2, tmp = u + 3;
            a.Prologue();
            for (int i = 0; i < _peakAcc; i++) a.Zero(i);
            a.Load(u, Assembler.Rdx, 0);
            a.Load(s, Assembler.Rcx, 0);
            if (Isa == CpuIsa.Avx2) a.Ones16(ones);
            int top = a.Position;
            for (int n = 0; n < PeakUnroll; n++)
                for (int i = 0; i < _peakAcc; i++)
                    if (Isa == CpuIsa.Avx2) a.DotAvx2(i, u, s, tmp + i % 4, ones);
                    else a.DotVnni(i, u, s);
            a.LoopR8(top);
            for (int i = 0; i < _peakAcc; i++) a.Store(i, Assembler.R9, i * _vec);
            a.Epilogue();
            return a.Build();
        }

        /// <summary>Confere os dois núcleos com a mesma conta feita em C# comum.</summary>
        public bool Verify()
        {
            int cols = _vec / 2;
            using (var m = new Buffers(_rows, _vec))
            {
                var got = new int[_rows * cols];
                fixed (int* g = got) _gemm(m.A, m.B, K4, g);
                for (int r = 0; r < _rows; r++)
                    for (int c = 0; c < cols; c++)
                    {
                        int want = 0;
                        for (int k = 0; k < K4; k++)
                            for (int j = 0; j < 4; j++)
                                want += (sbyte)m.A[(k * _rows + r) * 4 + j] * m.B[(k * cols + c) * 4 + j];
                        if (got[r * cols + c] != want) return false;
                    }

                const int loops = 10;
                var peak = new int[_peakAcc * _vec / 4];
                fixed (int* g = peak) _peak(m.A, m.B, loops, g);
                for (int i = 0; i < peak.Length; i++)
                {
                    int lane = i % (_vec / 4), one = 0;
                    for (int j = 0; j < 4; j++) one += (sbyte)m.A[lane * 4 + j] * m.B[lane * 4 + j];
                    if (peak[i] != one * loops * PeakUnroll) return false;
                }
            }
            return true;
        }

        /// <summary>Retorna TOPS (1 MAC = 2 operações), mediana das amostras de 1 segundo.</summary>
        public double Run(bool peak, int samples, Action<double> onSample, CancellationToken ct)
        {
            int n = Environment.ProcessorCount;
            var counts = new long[n * 16];      // um contador por linha de cache
            bool stop = false;
            Exception error = null;
            var threads = new Thread[n];
            const long peakLoops = 500;
            long perCall = peak ? peakLoops * PeakUnroll * _peakAcc * _vec : GemmMacs;

            for (int t = 0; t < n; t++)
            {
                int slot = t * 16;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        using (var m = new Buffers(_rows, _vec))
                            while (!Volatile.Read(ref stop))
                            {
                                if (peak)
                                {
                                    _peak(m.A, m.B, peakLoops, m.C);
                                    Volatile.Write(ref counts[slot], counts[slot] + 1);
                                    continue;
                                }
                                for (int i = 0; i < PanelsA; i++)
                                    for (int j = 0; j < PanelsB; j++)
                                        _gemm(m.A + i * m.SizeA, m.B + j * m.SizeB, K4, m.C + (i * PanelsB + j) * m.SizeC / 4);
                                Volatile.Write(ref counts[slot], counts[slot] + PanelsA * PanelsB);
                            }
                    }
                    catch (Exception e) { error = e; }
                }) { IsBackground = true };
                threads[t].Start();
            }

            var result = new List<double>();
            try
            {
                ct.WaitHandle.WaitOne(700);     // aquecimento: clock e cache
                for (int i = 0; i < samples && !ct.IsCancellationRequested; i++)
                {
                    long c0 = Sum(counts), t0 = Stopwatch.GetTimestamp();
                    ct.WaitHandle.WaitOne(1000);
                    long c1 = Sum(counts), t1 = Stopwatch.GetTimestamp();
                    if (ct.IsCancellationRequested) break;
                    double tops = (c1 - c0) * (double)perCall * 2 / ((t1 - t0) / (double)Stopwatch.Frequency) / 1e12;
                    result.Add(tops);
                    onSample?.Invoke(tops);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
                foreach (var t in threads) t.Join();
            }
            ct.ThrowIfCancellationRequested();
            if (error != null) throw error;
            return Stats.Median(result);
        }

        private static long Sum(long[] c)
        {
            long s = 0;
            for (int i = 0; i < c.Length; i += 16) s += Volatile.Read(ref c[i]);
            return s;
        }

        private sealed class Buffers : IDisposable
        {
            private readonly IntPtr _mem;
            public readonly byte* A, B;
            public readonly int* C;
            public readonly int SizeA, SizeB, SizeC;

            public Buffers(int rows, int vec)
            {
                SizeA = rows * 4 * K4; SizeB = vec * 2 * K4; SizeC = rows * 2 * vec;
                int a = SizeA * PanelsA, b = SizeB * PanelsB, c = SizeC * PanelsA * PanelsB;
                _mem = Marshal.AllocHGlobal(a + b + c + 4 * 4096);
                byte* p = Align((byte*)_mem);
                A = p; B = Align(A + a); C = (int*)Align(B + b);
                var rnd = new Random(7);
                for (int i = 0; i < a; i++) A[i] = (byte)rnd.Next(256);
                // 7 bits em B evita a saturação de vpmaddubsw no caminho AVX2.
                for (int i = 0; i < b; i++) B[i] = (byte)rnd.Next(128);
            }

            private static byte* Align(byte* p) => (byte*)(((long)p + 4095) & ~4095L);
            public void Dispose() => Marshal.FreeHGlobal(_mem);
        }

        private static CpuIsa Detect()
        {
            // push rbx; mov eax,ecx; mov ecx,edx; cpuid; grava eax,ebx,ecx,edx em [r8]; pop rbx; ret
            var cpuid = (delegate* unmanaged[Cdecl]<int, int, uint*, void>)Assembler.MakeExecutable(Assembler.EntryShim.Concat(new byte[] {
                0x53, 0x89, 0xC8, 0x89, 0xD1, 0x0F, 0xA2, 0x41, 0x89, 0x00, 0x41, 0x89, 0x58, 0x04,
                0x41, 0x89, 0x48, 0x08, 0x41, 0x89, 0x50, 0x0C, 0x5B, 0xC3 }).ToArray());
            uint* r = stackalloc uint[4];
            cpuid(0, 0, r);
            if (r[0] < 7) return CpuIsa.None;
            cpuid(1, 0, r);
            if ((r[2] & 1u << 27) == 0) return CpuIsa.None;     // OSXSAVE
            // xor ecx,ecx; xgetbv; ret
            var xgetbv = (delegate* unmanaged[Cdecl]<uint>)Assembler.MakeExecutable(new byte[] { 0x31, 0xC9, 0x0F, 0x01, 0xD0, 0xC3 });
            uint xcr0 = xgetbv();
            cpuid(7, 0, r);
            uint maxSub = r[0], ebx = r[1], ecx = r[2];
            if ((xcr0 & 6) != 6 || (ebx & 1u << 5) == 0) return CpuIsa.None;
            if ((xcr0 & 0xE6) == 0xE6 && (ebx & 1u << 16) != 0 && (ecx & 1u << 11) != 0) return CpuIsa.Avx512Vnni;
            if (maxSub >= 1)
            {
                cpuid(7, 1, r);
                if ((r[0] & 1u << 4) != 0) return CpuIsa.AvxVnni;
            }
            return CpuIsa.Avx2;
        }
    }

    internal static class Stats
    {
        public static double Median(List<double> v)
        {
            if (v.Count == 0) return 0;
            var s = v.OrderBy(x => x).ToList();
            int m = s.Count / 2;
            return s.Count % 2 == 1 ? s[m] : (s[m - 1] + s[m]) / 2;
        }
    }
}
