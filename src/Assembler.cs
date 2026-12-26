using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Topimetro
{
    /// <summary>
    /// Montador x64 mínimo: só as instruções dos núcleos de medição.
    /// Existe porque o .NET Framework não expõe AVX-512 VNNI / AVX-VNNI.
    /// </summary>
    internal sealed class Assembler
    {
        // Prefixo obrigatório (pp) e mapa de opcode.
        private const int P66 = 1, PF3 = 2, M0F = 1, M0F38 = 2;

        // Registradores gerais, na ordem dos argumentos do Win64.
        public const int Rcx = 1, Rdx = 2, R8 = 8, R9 = 9;

        private static bool Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private readonly List<byte> _code = new List<byte>();
        private readonly bool _evex;

        public Assembler(bool avx512) { _evex = avx512; }

        public int Position => _code.Count;
        public void Raw(params byte[] b) => _code.AddRange(b);
        private void Imm32(int v) => _code.AddRange(BitConverter.GetBytes(v));

        private void Prefix(int pp, int map, int reg, int vvvv, int rm, bool rmIsReg, bool broadcast)
        {
            int r = (~reg >> 3) & 1, b = (~rm >> 3) & 1;
            if (_evex)
            {
                int x = rmIsReg ? (~rm >> 4) & 1 : 1, r2 = (~reg >> 4) & 1;
                Raw(0x62,
                    (byte)(r << 7 | x << 6 | b << 5 | r2 << 4 | map),
                    (byte)((~vvvv & 15) << 3 | 4 | pp),
                    (byte)(2 << 5 | (broadcast ? 16 : 0) | ((~vvvv >> 4) & 1) << 3));
            }
            else
            {
                Raw(0xC4, (byte)(r << 7 | 1 << 6 | b << 5 | map), (byte)((~vvvv & 15) << 3 | 4 | pp));
            }
        }

        private void OpReg(int pp, int map, byte op, int reg, int vvvv, int rm)
        {
            Prefix(pp, map, reg, vvvv, rm, true, false);
            Raw(op, (byte)(0xC0 | (reg & 7) << 3 | rm & 7));
        }

        private void OpMem(int pp, int map, byte op, int reg, int vvvv, int baseReg, int disp, bool broadcast = false)
        {
            Prefix(pp, map, reg, vvvv, baseReg, false, broadcast);
            Raw(op, (byte)(0x80 | (reg & 7) << 3 | baseReg & 7));
            Imm32(disp);
        }

        public void Zero(int d) => OpReg(P66, M0F, 0xEF, d, d, d);
        public void Load(int d, int baseReg, int disp) => OpMem(PF3, M0F, 0x6F, d, 0, baseReg, disp);
        public void Store(int s, int baseReg, int disp) => OpMem(PF3, M0F, 0x7F, s, 0, baseReg, disp);
        public void Broadcast32(int d, int baseReg, int disp) => OpMem(P66, M0F38, 0x58, d, 0, baseReg, disp);

        /// <summary>acc += soma de 4 produtos u8 x s8, por faixa de 32 bits (VNNI).</summary>
        public void DotVnni(int acc, int u8, int s8) => OpReg(P66, M0F38, 0x50, acc, u8, s8);
        public void DotVnniBroadcast(int acc, int u8, int baseReg, int disp) =>
            OpMem(P66, M0F38, 0x50, acc, u8, baseReg, disp, true);

        /// <summary>O mesmo que DotVnni em três instruções AVX2.</summary>
        public void DotAvx2(int acc, int u8, int s8, int tmp, int ones)
        {
            OpReg(P66, M0F38, 0x04, tmp, u8, s8);   // vpmaddubsw
            OpReg(P66, M0F, 0xF5, tmp, tmp, ones);  // vpmaddwd
            OpReg(P66, M0F, 0xFE, acc, acc, tmp);   // vpaddd
        }

        public void Ones16(int d)
        {
            OpReg(P66, M0F, 0x75, d, d, d);         // vpcmpeqw: tudo 1
            OpReg(P66, M0F, 0x71, 2, d, d);         // vpsrlw d, d, 15
            Raw(15);
        }

        public void AddRcx(int v) { Raw(0x48, 0x81, 0xC1); Imm32(v); }
        public void AddRdx(int v) { Raw(0x48, 0x81, 0xC2); Imm32(v); }

        public void LoopR8(int target)
        {
            Raw(0x49, 0xFF, 0xC8);                  // dec r8
            Raw(0x0F, 0x85);                        // jnz target
            Imm32(target - (_code.Count + 4));
        }

        /// <summary>
        /// Os núcleos usam rcx, rdx, r8, r9 (Win64). No Linux os argumentos chegam em rdi, rsi, rdx, rcx:
        /// mov r9,rcx; mov r8,rdx; mov rdx,rsi; mov rcx,rdi.
        /// </summary>
        public static readonly byte[] EntryShim = Windows
            ? new byte[0]
            : new byte[] { 0x49, 0x89, 0xC9, 0x49, 0x89, 0xD0, 0x48, 0x89, 0xF2, 0x48, 0x89, 0xF9 };

        // xmm6-xmm15 pertencem a quem chama na convenção Win64.
        public void Prologue() { Raw(EntryShim); Raw(0x48, 0x81, 0xEC); Imm32(0xA8); SaveRestore(0x11); }
        public void Epilogue()
        {
            Raw(0xC5, 0xF8, 0x77);                  // vzeroupper
            SaveRestore(0x10);
            Raw(0x48, 0x81, 0xC4); Imm32(0xA8);
            Raw(0xC3);
        }

        private void SaveRestore(byte op)
        {
            for (int x = 6; x < 16; x++)
            {
                if (x >= 8) Raw(0x44);
                Raw(0x0F, op, (byte)(0x84 | (x & 7) << 3), 0x24);
                Imm32((x - 6) * 16);
            }
        }

        public IntPtr Build() => MakeExecutable(_code.ToArray());

        public static IntPtr MakeExecutable(byte[] code)
        {
            var size = (UIntPtr)(uint)code.Length;
            if (!Windows)
            {
                IntPtr m = mmap(IntPtr.Zero, size, 3, 0x22, -1, IntPtr.Zero);      // leitura e escrita, privada e anônima
                if (m == new IntPtr(-1)) throw new OutOfMemoryException();
                Marshal.Copy(code, 0, m, code.Length);
                if (mprotect(m, size, 5) != 0) throw new InvalidOperationException(L.T("O sistema não permitiu executar o código de medição.", "The system did not allow the measurement code to run."));
                return m;
            }
            IntPtr p = VirtualAlloc(IntPtr.Zero, size, 0x3000, 0x04);
            if (p == IntPtr.Zero) throw new OutOfMemoryException();
            Marshal.Copy(code, 0, p, code.Length);
            // Nunca gravável e executável ao mesmo tempo.
            if (!VirtualProtect(p, size, 0x20, out _)) throw new System.ComponentModel.Win32Exception();
            FlushInstructionCache(GetCurrentProcess(), p, size);
            return p;
        }

        [DllImport("libc.so.6")] private static extern IntPtr mmap(IntPtr a, UIntPtr s, int prot, int flags, int fd, IntPtr off);
        [DllImport("libc.so.6")] private static extern int mprotect(IntPtr a, UIntPtr s, int prot);
        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr s, uint t, uint p);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualProtect(IntPtr a, UIntPtr s, uint p, out uint old);
        [DllImport("kernel32.dll")] private static extern bool FlushInstructionCache(IntPtr h, IntPtr a, UIntPtr s);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    }
}
