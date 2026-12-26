using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Topimetro
{
    /// <summary>Uma combinação de tamanhos que a unidade matricial da GPU aceita: C[M,N] += A[M,K] x B[K,N].</summary>
    internal struct MatrixConfig
    {
        public int M, N, K;
        public bool Float16;
        public int BlockRows, BlockCols;    // quantas matrizes C cada subgrupo acumula
        public bool Peak;                   // só registradores, sem reler a memória
        public const int PeakRepeats = 256;
        public bool Dot;                    // shader comum com produto escalar INT8, sem unidade matricial
        public bool Accumulate;             // usa a instrução que já soma ao acumulador (com saturação)
        public int DotRows, DotCols;        // bloco de C por invocação, múltiplos de 4
        public const int DotUnroll = 8;
    }

    /// <summary>
    /// Gera em SPIR-V a multiplicação em blocos com VK_KHR_cooperative_matrix.
    /// Cada subgrupo calcula um bloco inteiro de C, percorrendo K.
    /// </summary>
    internal sealed class VulkanShader
    {
        private readonly List<uint> _head = new List<uint>(), _types = new List<uint>(), _code = new List<uint>();
        private uint _next = 1;

        private uint Id() => _next++;
        private static void Emit(List<uint> to, int op, params uint[] w)
        {
            to.Add((uint)(w.Length + 1) << 16 | (uint)op);
            to.AddRange(w);
        }
        private uint Type(int op, params uint[] w) { uint id = Id(); Emit(_types, op, new[] { id }.Concat(w).ToArray()); return id; }
        private uint Const(uint type, uint v) { uint id = Id(); Emit(_types, 43, type, id, v); return id; }
        private uint Var(uint type, uint storage) { uint id = Id(); Emit(_types, 59, type, id, storage); return id; }
        private uint Op(int op, uint type, params uint[] w) { uint id = Id(); Emit(_code, op, new[] { type, id }.Concat(w).ToArray()); return id; }
        private static uint[] Text(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            var w = new uint[b.Length / 4 + 1];
            for (int i = 0; i < b.Length; i++) w[i / 4] |= (uint)b[i] << (i % 4 * 8);
            return w;
        }

        public static uint[] Build(MatrixConfig c, int n, int subgroupSize) =>
            c.Dot ? new VulkanShader().GenerateDot(c, (uint)n) : new VulkanShader().Generate(c, (uint)n, (uint)subgroupSize);

        /// <summary>Valor inicial de cada acumulador do pico por produto escalar.</summary>
        public static uint DotSeed(uint x, uint y, uint i) => unchecked(x * 2654435761u + y * 40503u + i * 9973u + 1);

        /// <summary>
        /// INT8 com OpSDot (4 multiplicações com soma por instrução), para GPUs sem matrizes cooperativas.
        /// Cada invocação calcula um bloco de C = A x B, lendo B transposta.
        /// No pico, acc += dot(acc, b): cada passo depende do anterior, então o driver não pode simplificar.
        /// </summary>
        private uint[] GenerateDot(MatrixConfig c, uint n)
        {
            const uint Input = 1, Function = 7, StorageBuffer = 12;
            uint tVoid = Type(19), tFn = Type(33, tVoid), tBool = Type(20), tU32 = Type(21, 32, 0), tI32 = Type(21, 32, 1);
            uint tV3 = Type(23, tU32, 3), tV4 = Type(23, tU32, 4);
            uint pV3 = Type(32, Input, tV3), pU32 = Type(32, Function, tU32);
            uint tArr = Type(29, tV4), tBlock = Type(30, tArr);
            uint pBlock = Type(32, StorageBuffer, tBlock), pV4 = Type(32, StorageBuffer, tV4);
            var consts = new Dictionary<uint, uint>();
            uint U(uint v) { if (!consts.TryGetValue(v, out uint id)) consts[v] = id = Const(tU32, v); return id; }
            Const(tU32, (uint)DateTime.UtcNow.Ticks);                   // shader inédito: ver Generate

            uint gid = Var(pV3, Input);
            uint bufA = Var(pBlock, StorageBuffer), bufB = Var(pBlock, StorageBuffer), bufC = Var(pBlock, StorageBuffer);
            uint Add(uint a, uint b) => Op(128, tU32, a, b);
            uint Mul(uint a, uint b) => Op(132, tU32, a, b);
            uint LoadV4(uint buf, uint idx) => Op(61, tV4, Op(65, pV4, buf, U(0), idx));
            uint DotAdd(uint acc, uint a, uint b) => c.Accumulate
                ? Op(124, tU32, Op(4453, tI32, a, b, Op(124, tI32, acc), 0))
                : Add(acc, Op(124, tU32, Op(4450, tI32, a, b, 0)));

            uint main = Id();
            Emit(_code, 54, tVoid, main, 0, tFn);
            Emit(_code, 248, Id());
            int rows = c.DotRows, cols = c.DotCols, accs = c.Peak ? 8 : rows * cols;
            uint kVar = Op(59, pU32, Function);
            var acc = new uint[accs];
            for (int i = 0; i < accs; i++) acc[i] = Op(59, pU32, Function);
            uint g = Op(61, tV3, gid), gx = Op(81, tU32, g, 0), gy = Op(81, tU32, g, 1);
            var bs = new uint[8];
            if (c.Peak)
            {
                uint seed = Add(Mul(gx, U(2654435761u)), Mul(gy, U(40503u)));
                for (uint i = 0; i < 8; i++) Emit(_code, 62, acc[i], Add(seed, U(i * 9973u + 1)));
                for (uint v = 0; v < 2; v++) { uint q = LoadV4(bufB, U(v)); for (uint e = 0; e < 4; e++) bs[v * 4 + e] = Op(81, tU32, q, e); }
            }
            else foreach (uint v in acc) Emit(_code, 62, v, U(0));
            Emit(_code, 62, kVar, U(0));

            uint head = Id(), test = Id(), body = Id(), cont = Id(), exit = Id();
            Emit(_code, 249, head);
            Emit(_code, 248, head);
            Emit(_code, 246, exit, cont, 0);
            Emit(_code, 249, test);
            Emit(_code, 248, test);
            uint kv = Op(61, tU32, kVar);
            Emit(_code, 250, Op(176, tBool, kv, U(c.Peak ? MatrixConfig.PeakRepeats : n / 16)), body, exit);
            Emit(_code, 248, body);
            if (c.Peak)
            {
                for (int u = 0; u < MatrixConfig.DotUnroll; u++)
                    for (int i = 0; i < accs; i++) { uint old = Op(61, tU32, acc[i]); Emit(_code, 62, acc[i], DotAdd(old, old, bs[i])); }
            }
            else
            {
                // Uma leitura de 16 elementos de cada linha de A e de cada coluna de B.
                var a4 = new uint[rows]; var b4 = new uint[cols];
                for (uint r = 0; r < rows; r++) a4[r] = LoadV4(bufA, Add(Mul(Add(Mul(gy, U((uint)rows)), U(r)), U(n / 16)), kv));
                for (uint r = 0; r < cols; r++) b4[r] = LoadV4(bufB, Add(Mul(Add(Mul(gx, U((uint)cols)), U(r)), U(n / 16)), kv));
                for (int r = 0; r < rows; r++)
                    for (int s = 0; s < cols; s++)
                    {
                        uint v = Op(61, tU32, acc[r * cols + s]);
                        for (uint e = 0; e < 4; e++) v = DotAdd(v, Op(81, tU32, a4[r], e), Op(81, tU32, b4[s], e));
                        Emit(_code, 62, acc[r * cols + s], v);
                    }
            }
            Emit(_code, 249, cont);
            Emit(_code, 248, cont);
            Emit(_code, 62, kVar, Add(kv, U(1)));
            Emit(_code, 249, head);
            Emit(_code, 248, exit);
            for (uint r = 0; r < accs / 4; r++)
            {
                var e = new uint[4];
                for (uint s = 0; s < 4; s++) e[s] = Op(61, tU32, acc[r * 4 + s]);
                uint at = c.Peak
                    ? Add(Mul(Add(Mul(gy, U(n / 4)), gx), U(2)), U(r))
                    : Add(Mul(Add(Mul(gy, U((uint)rows)), U(r * 4 / (uint)cols)), U(n / 4)), Add(Mul(gx, U((uint)cols / 4)), U(r % ((uint)cols / 4))));
                Emit(_code, 62, Op(65, pV4, bufC, U(0), at), Op(80, tV4, e));
            }
            Emit(_code, 253);
            Emit(_code, 56);

            Emit(_head, 17, 1);
            Emit(_head, 17, 6019);
            Emit(_head, 17, 6018);
            Emit(_head, 14, 0, 1);
            Emit(_head, 15, new uint[] { 5, main }.Concat(Text("main")).Concat(new[] { gid, bufA, bufB, bufC }).ToArray());
            Emit(_head, 16, main, 17, 8, 8, 1);
            Emit(_head, 71, gid, 11, 28);                               // GlobalInvocationId
            return Finish(tArr, tBlock, bufA, bufB, bufC);
        }

        private uint[] Finish(uint tArr, uint tBlock, params uint[] buffers)
        {
            Emit(_head, 71, tArr, 6, 16);
            Emit(_head, 71, tBlock, 2);
            Emit(_head, 72, tBlock, 0, 35, 0);
            uint bind = 0;
            foreach (uint v in buffers) { Emit(_head, 71, v, 34, 0); Emit(_head, 71, v, 33, bind++); }
            return new uint[] { 0x07230203, 0x00010600, 0, _next, 0 }.Concat(_head).Concat(_types).Concat(_code).ToArray();
        }

        private uint[] Generate(MatrixConfig c, uint n, uint sg)
        {
            const uint Input = 1, Function = 7, StorageBuffer = 12, Subgroup = 3;
            uint inSize = c.Float16 ? 2u : 1u, outSize = c.Float16 ? 2u : 4u;

            // Tipos e constantes.
            uint tVoid = Type(19), tFn = Type(33, tVoid), tBool = Type(20), tU32 = Type(21, 32, 0);
            uint tIn = c.Float16 ? Type(22, 16) : Type(21, 8, 1);
            uint tOut = c.Float16 ? tIn : Type(21, 32, 1);
            uint tV3 = Type(23, tU32, 3), tV4 = Type(23, tU32, 4);
            uint pV3 = Type(32, Input, tV3), pU32 = Type(32, Function, tU32);
            uint tArr = Type(29, tV4), tBlock = Type(30, tArr);
            uint pBlock = Type(32, StorageBuffer, tBlock), pV4 = Type(32, StorageBuffer, tV4);

            var consts = new Dictionary<uint, uint>();
            uint U(uint v) { if (!consts.TryGetValue(v, out uint id)) consts[v] = id = Const(tU32, v); return id; }

            uint m = (uint)c.M, nn = (uint)c.N, k = (uint)c.K;
            uint tA = Type(4456, tIn, U(Subgroup), U(m), U(k), U(0));
            uint tB = Type(4456, tIn, U(Subgroup), U(k), U(nn), U(1));
            uint tC = Type(4456, tOut, U(Subgroup), U(m), U(nn), U(2));
            uint pC = Type(32, Function, tC);
            uint zeroS = Const(tOut, 0), zeroC = Id();
            Emit(_types, 44, tC, zeroC, zeroS);

            // Constante sem uso, diferente a cada vez. Com o driver NVIDIA 621.47, shaders repetidos (cache do driver)
            // sofriam pausas de 1 a 4 s no teste de matriz; com shader inédito elas não apareceram. Causa exata
            // desconhecida: o teste de pico ainda tem uma pausa ocasional, que a mediana dos lotes absorve.
            Const(tU32, (uint)DateTime.UtcNow.Ticks);

            uint gid = Var(pV3, Input);
            uint bufA = Var(pBlock, StorageBuffer), bufB = Var(pBlock, StorageBuffer), bufC = Var(pBlock, StorageBuffer);

            // Corpo.
            uint main = Id();
            Emit(_code, 54, tVoid, main, 0, tFn);
            Emit(_code, 248, Id());
            int blocks = c.BlockRows * c.BlockCols;
            uint kVar = Op(59, pU32, Function);
            var acc = new uint[blocks];
            for (int i = 0; i < blocks; i++) acc[i] = Op(59, pC, Function);
            foreach (uint v in acc) Emit(_code, 62, v, zeroC);
            Emit(_code, 62, kVar, U(0));

            uint g = Op(61, tV3, gid);
            uint row0 = Op(132, tU32, Op(81, tU32, g, 1), U((uint)c.BlockRows * m));
            uint col0 = Op(132, tU32, Op(81, tU32, g, 0), U((uint)c.BlockCols * nn));

            // Endereço em elementos de 16 bytes: (linha * n + coluna) * tamanho / 16.
            uint At(uint buf, uint row, uint col, uint size)
            {
                uint idx = Op(128, tU32, Op(132, tU32, row, U(n * size / 16)), Op(134, tU32, col, U(16 / size)));
                return Op(65, pV4, buf, U(0), idx);
            }
            var ma = new uint[c.BlockRows];
            var mb = new uint[c.BlockCols];
            void LoadInputs(uint at)
            {
                for (int i = 0; i < ma.Length; i++)
                    ma[i] = Op(4457, tA, At(bufA, Op(128, tU32, row0, U((uint)i * m)), at, inSize), U(0), U(n * inSize / 16));
                for (int j = 0; j < mb.Length; j++)
                    mb[j] = Op(4457, tB, At(bufB, at, Op(128, tU32, col0, U((uint)j * nn)), inSize), U(0), U(n * inSize / 16));
            }
            if (c.Peak) LoadInputs(U(0));

            uint head = Id(), test = Id(), body = Id(), cont = Id(), exit = Id();
            Emit(_code, 249, head);
            Emit(_code, 248, head);
            Emit(_code, 246, exit, cont, 0);
            Emit(_code, 249, test);
            Emit(_code, 248, test);
            uint kv = Op(61, tU32, kVar);
            Emit(_code, 250, Op(176, tBool, kv, U(c.Peak ? MatrixConfig.PeakRepeats : n)), body, exit);
            Emit(_code, 248, body);

            if (!c.Peak) LoadInputs(kv);
            for (int i = 0; i < ma.Length; i++)
                for (int j = 0; j < mb.Length; j++)
                {
                    uint v = acc[i * c.BlockCols + j], old = Op(61, tC, v);
                    // 15 = A, B, C e resultado com sinal.
                    uint sum = c.Float16 ? Op(4459, tC, ma[i], mb[j], old) : Op(4459, tC, ma[i], mb[j], old, 15);
                    Emit(_code, 62, v, sum);
                }
            Emit(_code, 249, cont);
            Emit(_code, 248, cont);
            Emit(_code, 62, kVar, Op(128, tU32, kv, U(c.Peak ? 1 : k)));
            Emit(_code, 249, head);
            Emit(_code, 248, exit);
            for (int i = 0; i < ma.Length; i++)
                for (int j = 0; j < mb.Length; j++)
                {
                    uint p = At(bufC, Op(128, tU32, row0, U((uint)i * m)), Op(128, tU32, col0, U((uint)j * nn)), outSize);
                    uint stride = U(n * outSize / 16);
                    Emit(_code, 4458, p, Op(61, tC, acc[i * c.BlockCols + j]), U(0), stride);
                }
            Emit(_code, 253);
            Emit(_code, 56);

            // Cabeçalho: capacidades, ponto de entrada e decorações.
            Emit(_head, 17, 1);
            Emit(_head, 17, 5345);
            Emit(_head, 17, 6022);
            Emit(_head, 17, c.Float16 ? 9u : 39u);
            Emit(_head, 10, Text("SPV_KHR_cooperative_matrix"));
            Emit(_head, 14, 0, 3);
            Emit(_head, 15, new uint[] { 5, main }.Concat(Text("main")).Concat(new[] { gid, bufA, bufB, bufC }).ToArray());
            Emit(_head, 16, main, 17, sg, 1, 1);
            Emit(_head, 71, gid, 11, 26);                               // WorkgroupId
            return Finish(tArr, tBlock, bufA, bufB, bufC);
        }
    }
}
