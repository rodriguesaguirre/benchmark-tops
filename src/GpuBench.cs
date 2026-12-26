using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Topimetro
{

    /// <summary>
    /// Multiplicação de matrizes pelo DirectML do próprio Windows. O DirectML aciona as
    /// unidades de IA da placa (ex.: Tensor Cores) quando o driver as oferece.
    /// As interfaces COM são chamadas direto pela vtable, sem bibliotecas externas.
    /// </summary>
    internal sealed unsafe class GpuBench : IDisposable
    {
        private readonly List<IntPtr> _owned = new List<IntPtr>();
        private void* _dev, _queue, _alloc, _list, _fence, _dml, _recorder;
        private ulong _fenceValue;

        #region Enumeração

        public static List<GpuInfo> Enumerate()
        {
            var result = new List<GpuInfo>();
            var seen = new HashSet<long>();
            void* f = CreateFactory();
            try
            {
                for (uint i = 0; ; i++)
                {
                    void* ad;
                    if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)V(f, 12))(f, i, &ad) < 0) break;
                    try
                    {
                        AdapterDesc d;
                        Check(((delegate* unmanaged[Stdcall]<void*, AdapterDesc*, int>)V(ad, 10))(ad, &d), "GetDesc1");
                        // Fora: adaptador por software, "Microsoft Basic Render" e duplicatas.
                        if ((d.Flags & 2) != 0 || d.VendorId == 0x1414 || !seen.Add(d.Luid)) continue;
                        Guid iid = IidDevice;
                        if (D3D12CreateDevice(ad, 0xB000, &iid, null) < 0) continue;
                        result.Add(new GpuInfo { Name = new string((char*)d.Description).Trim(), Index = (int)i, Luid = d.Luid });
                    }
                    finally { Release(ad); }
                }
            }
            finally { Release(f); }
            return result;
        }

        private static void* CreateFactory()
        {
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            void* f;
            Check(CreateDXGIFactory1(&iid, &f), "CreateDXGIFactory1");
            return f;
        }

        #endregion

        public GpuBench(GpuInfo gpu)
        {
            try
            {
                void* factory = Own(CreateFactory()), adapter;
                Check(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)V(factory, 12))(factory, (uint)gpu.Index, &adapter), "EnumAdapters1");
                Own(adapter);

                void* p;
                Guid iid = IidDevice;
                Check(D3D12CreateDevice(adapter, 0xB000, &iid, &p), "D3D12CreateDevice"); _dev = Own(p);

                var qd = new QueueDesc { Type = Compute };
                iid = new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
                Check(((delegate* unmanaged[Stdcall]<void*, QueueDesc*, Guid*, void**, int>)V(_dev, 8))(_dev, &qd, &iid, &p), "CreateCommandQueue"); _queue = Own(p);
                iid = new Guid("6102dee4-af59-4b09-b999-b44d73f09b24");
                Check(((delegate* unmanaged[Stdcall]<void*, int, Guid*, void**, int>)V(_dev, 9))(_dev, Compute, &iid, &p), "CreateCommandAllocator"); _alloc = Own(p);
                iid = new Guid("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
                Check(((delegate* unmanaged[Stdcall]<void*, uint, int, void*, void*, Guid*, void**, int>)V(_dev, 12))(_dev, 0, Compute, _alloc, null, &iid, &p), "CreateCommandList"); _list = Own(p);
                iid = new Guid("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
                Check(((delegate* unmanaged[Stdcall]<void*, ulong, int, Guid*, void**, int>)V(_dev, 36))(_dev, 0, 0, &iid, &p), "CreateFence"); _fence = Own(p);

                iid = new Guid("6dbd6437-96fd-423f-a98c-ae5e7c2a573f");
                Check(DMLCreateDevice(_dev, 0, &iid, &p), "DMLCreateDevice"); _dml = Own(p);
                iid = new Guid("e6857a76-2e3e-4fdd-bff4-5d2ba10fb453");
                Check(((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)V(_dml, 11))(_dml, &iid, &p), "CreateCommandRecorder"); _recorder = Own(p);
            }
            catch { Dispose(); throw; }
        }

        /// <summary>Multiplica duas matrizes n x n e retorna TOPS; confere o resultado.</summary>
        public double Run(Precision prec, int n, double warm, int samples, double seconds, Action<double> onSample, CancellationToken ct)
        {
            int mark = _owned.Count;
            try { return RunCore(new TestMatrices(prec, n), warm, samples, seconds, onSample, ct); }
            finally
            {
                for (int i = _owned.Count - 1; i >= mark; i--) Release((void*)_owned[i]);
                _owned.RemoveRange(mark, _owned.Count - mark);
            }
        }

        private double RunCore(TestMatrices data, double warm, int samples, double seconds, Action<double> onSample, CancellationToken ct)
        {
            ulong inBytes = data.InBytes, outBytes = data.OutBytes;
            void* a = CreateBuffer(1, inBytes), b = CreateBuffer(1, inBytes), o = CreateBuffer(1, outBytes);
            void* up = CreateBuffer(2, inBytes * 2), back = CreateBuffer(3, outBytes);
            data.Write(Map(up));
            Unmap(up);
            Copy(a, 0, up, 0, inBytes); Copy(b, 0, up, inBytes, inBytes);
            Execute();

            void* op = CompileOperator(data);
            void* init; Guid iid = new Guid("427c1113-435c-469c-8676-4d5dd072f813");
            Check(((delegate* unmanaged[Stdcall]<void*, uint, void**, Guid*, void**, int>)V(_dml, 10))(_dml, 1, &op, &iid, &init), "CreateOperatorInitializer"); Own(init);
            BindingProps pi = Props(init), po = Props(op);

            uint count = Math.Max(1, Math.Max(pi.Descriptors, po.Descriptors));
            var hd = new HeapDesc { Type = 0, Count = count, Flags = 1 };
            void* heap; iid = new Guid("8efb471d-616c-4f49-90f7-127bb763fa51");
            Check(((delegate* unmanaged[Stdcall]<void*, HeapDesc*, Guid*, void**, int>)V(_dev, 14))(_dev, &hd, &iid, &heap), "CreateDescriptorHeap"); Own(heap);

            ulong temp = Math.Max(pi.Temporary, po.Temporary);
            void* tmpBuf = temp > 0 ? CreateBuffer(1, temp) : null;
            void* perBuf = po.Persistent > 0 ? CreateBuffer(1, po.Persistent) : null;

            // Inicialização do operador.
            void* table = Table(init, heap, count);
            BindOne(table, 10, tmpBuf, pi.Temporary);
            if (perBuf != null) BindMany(table, 9, new[] { (IntPtr)perBuf }, new[] { po.Persistent });
            Record(init, table, heap, 1);
            Execute();

            // Execução.
            table = Table(op, heap, count);
            if (data.Float16) BindMany(table, 8, new[] { (IntPtr)a, (IntPtr)b, IntPtr.Zero }, new[] { inBytes, inBytes, 0UL });
            else BindMany(table, 8, new[] { (IntPtr)a, IntPtr.Zero, (IntPtr)b, IntPtr.Zero }, new[] { inBytes, 0UL, inBytes, 0UL });
            BindMany(table, 9, new[] { (IntPtr)o }, new[] { outBytes });
            BindOne(table, 10, tmpBuf, po.Temporary);
            BindOne(table, 11, perBuf, po.Persistent);

            void* cop = op, cheap = heap;      // cópias: a lambda não pode capturar locais cujo endereço foi usado
            double result = GpuLoop.Measure(times => { Record(cop, table, cheap, times); return Execute(); }, data.Ops, warm, samples, seconds, onSample, ct);

            Copy(back, 0, o, 0, outBytes);
            Execute();
            byte* res = Map(back);
            try { data.Verify(res, data.N, 1); }
            finally { Unmap(back); }
            return result;
        }

        #region DirectML

        private void* CompileOperator(TestMatrices data)
        {
            bool f16 = data.Float16;
            uint* sizes = stackalloc uint[4] { 1, 1, (uint)data.N, (uint)data.N };
            var bi = new BufferTensor { DataType = f16 ? 2 : 8, DimCount = 4, Sizes = sizes, Total = data.InBytes };
            var bo = new BufferTensor { DataType = f16 ? 2 : 6, DimCount = 4, Sizes = sizes, Total = data.OutBytes };
            var ti = new TypedPtr { Type = 1, Desc = &bi };
            var to = new TypedPtr { Type = 1, Desc = &bo };
            var gemm = new GemmDesc { A = &ti, B = &ti, Output = &to, Alpha = 1 };
            var mmi = new MatMulIntDesc { A = &ti, B = &ti, Output = &to };
            var od = f16 ? new TypedPtr { Type = 54, Desc = &gemm } : new TypedPtr { Type = 117, Desc = &mmi };

            void* op, compiled;
            Guid iid = new Guid("26caae7a-3081-4633-9581-226fbe57695d");
            Check(((delegate* unmanaged[Stdcall]<void*, TypedPtr*, Guid*, void**, int>)V(_dml, 8))(_dml, &od, &iid, &op), "CreateOperator"); Own(op);
            iid = new Guid("6b15e56a-bf5c-4902-92d8-da3a650afea4");
            Check(((delegate* unmanaged[Stdcall]<void*, void*, int, Guid*, void**, int>)V(_dml, 9))(_dml, op, 0, &iid, &compiled), "CompileOperator");
            return Own(compiled);
        }

        private static BindingProps Props(void* dispatchable)
        {
            BindingProps r;
            ((delegate* unmanaged[Stdcall]<void*, BindingProps*, BindingProps*>)V(dispatchable, 8))(dispatchable, &r);
            return r;
        }

        private void* Table(void* dispatchable, void* heap, uint count)
        {
            ulong cpu, gpu;
            ((delegate* unmanaged[Stdcall]<void*, ulong*, ulong*>)V(heap, 9))(heap, &cpu);
            ((delegate* unmanaged[Stdcall]<void*, ulong*, ulong*>)V(heap, 10))(heap, &gpu);
            var d = new TableDesc { Dispatchable = dispatchable, Cpu = cpu, Gpu = gpu, Count = count };
            void* t; Guid iid = new Guid("29c687dc-de74-4e3b-ab00-1168f2fc3cfc");
            Check(((delegate* unmanaged[Stdcall]<void*, TableDesc*, Guid*, void**, int>)V(_dml, 12))(_dml, &d, &iid, &t), "CreateBindingTable");
            return Own(t);
        }

        private static void BindOne(void* table, int slot, void* buffer, ulong size)
        {
            if (buffer == null || size == 0) return;
            var bb = new BufferBinding { Buffer = buffer, Size = size };
            var d = new TypedPtr { Type = 1, Desc = &bb };
            ((delegate* unmanaged[Stdcall]<void*, TypedPtr*, void>)V(table, slot))(table, &d);
        }

        private static void BindMany(void* table, int slot, IntPtr[] buffers, ulong[] sizes)
        {
            var bb = stackalloc BufferBinding[buffers.Length];
            var d = stackalloc TypedPtr[buffers.Length];
            for (int i = 0; i < buffers.Length; i++)
            {
                bb[i] = new BufferBinding { Buffer = (void*)buffers[i], Size = sizes[i] };
                d[i] = buffers[i] == IntPtr.Zero ? default : new TypedPtr { Type = 1, Desc = &bb[i] };
            }
            ((delegate* unmanaged[Stdcall]<void*, uint, TypedPtr*, void>)V(table, slot))(table, (uint)buffers.Length, d);
        }

        private void Record(void* dispatchable, void* table, void* heap, int times)
        {
            ((delegate* unmanaged[Stdcall]<void*, uint, void**, void>)V(_list, 28))(_list, 1, &heap);
            var barrier = new Barrier { Type = 2 };
            for (int i = 0; i < times; i++)
            {
                ((delegate* unmanaged[Stdcall]<void*, void*, void*, void*, void>)V(_recorder, 8))(_recorder, _list, dispatchable, table);
                ((delegate* unmanaged[Stdcall]<void*, uint, Barrier*, void>)V(_list, 26))(_list, 1, &barrier);
            }
        }

        #endregion

        #region Direct3D 12

        /// <summary>Envia a lista, espera terminar e devolve os segundos gastos.</summary>
        private double Execute()
        {
            Check(((delegate* unmanaged[Stdcall]<void*, int>)V(_list, 9))(_list), "Close");
            void* l = _list;
            long t0 = Stopwatch.GetTimestamp();
            ((delegate* unmanaged[Stdcall]<void*, uint, void**, void>)V(_queue, 10))(_queue, 1, &l);
            ulong v = ++_fenceValue;
            Check(((delegate* unmanaged[Stdcall]<void*, void*, ulong, int>)V(_queue, 14))(_queue, _fence, v), "Signal");
            // Sem evento, a chamada só retorna quando a GPU termina.
            Check(((delegate* unmanaged[Stdcall]<void*, ulong, IntPtr, int>)V(_fence, 9))(_fence, v, IntPtr.Zero), "SetEventOnCompletion");
            double s = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            Check(((delegate* unmanaged[Stdcall]<void*, int>)V(_dev, 37))(_dev), "GPU");
            Check(((delegate* unmanaged[Stdcall]<void*, int>)V(_alloc, 8))(_alloc), "Reset");
            Check(((delegate* unmanaged[Stdcall]<void*, void*, void*, int>)V(_list, 10))(_list, _alloc, null), "Reset");
            return s;
        }

        /// <param name="heapType">1 = GPU, 2 = envio, 3 = leitura.</param>
        private void* CreateBuffer(int heapType, ulong size)
        {
            var hp = new HeapProps { Type = heapType };
            var d = new ResourceDesc { Dimension = 1, Width = (size + 255) & ~255UL, Height = 1, Depth = 1, Mips = 1, SampleCount = 1, Layout = 1, Flags = heapType == 1 ? 4 : 0 };
            int state = heapType == 1 ? 0 : heapType == 2 ? 0xAC3 : 0x400;
            void* p; Guid iid = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
            Check(((delegate* unmanaged[Stdcall]<void*, HeapProps*, int, ResourceDesc*, int, void*, Guid*, void**, int>)V(_dev, 27))(_dev, &hp, 0, &d, state, null, &iid, &p), "CreateCommittedResource");
            return Own(p);
        }

        private void Copy(void* dst, ulong dstAt, void* src, ulong srcAt, ulong size) =>
            ((delegate* unmanaged[Stdcall]<void*, void*, ulong, void*, ulong, ulong, void>)V(_list, 15))(_list, dst, dstAt, src, srcAt, size);

        private static byte* Map(void* r)
        {
            void* p;
            Check(((delegate* unmanaged[Stdcall]<void*, uint, void*, void**, int>)V(r, 8))(r, 0, null, &p), "Map");
            return (byte*)p;
        }

        private static void Unmap(void* r) => ((delegate* unmanaged[Stdcall]<void*, uint, void*, void>)V(r, 9))(r, 0, null);

        #endregion

        #region COM

        private const int Compute = 2;
        private static readonly Guid IidDevice = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");

        private static void* V(void* obj, int slot) => (*(void***)obj)[slot];
        private static void Release(void* p) => Marshal.Release((IntPtr)p);
        private void* Own(void* p) { _owned.Add((IntPtr)p); return p; }

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidOperationException($"{what}: {L.T("falhou", "failed")} (0x{hr:X8}).");
        }

        public void Dispose()
        {
            for (int i = _owned.Count - 1; i >= 0; i--) Release((void*)_owned[i]);
            _owned.Clear();
        }

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(Guid* iid, void** p);
        [DllImport("d3d12.dll")] private static extern int D3D12CreateDevice(void* adapter, int level, Guid* iid, void** p);
        [DllImport("DirectML.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int DMLCreateDevice(void* device, int flags, Guid* iid, void** p);

        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterDesc
        {
            public fixed ushort Description[128]; // char impediria a passagem por ponteiro
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            private uint _luidLow; private int _luidHigh;
            public uint Flags;
            public long Luid => (long)_luidHigh << 32 | _luidLow;
        }
        private struct QueueDesc { public int Type, Priority, Flags; public uint Node; }
        private struct HeapDesc { public int Type; public uint Count; public int Flags; public uint Node; }
        private struct HeapProps { public int Type, Cpu, Pool; public uint Create, Visible; }
        private struct ResourceDesc
        {
            public int Dimension; public ulong Alignment, Width; public uint Height; public ushort Depth, Mips;
            public int Format; public uint SampleCount, SampleQuality; public int Layout, Flags;
        }
        private struct Barrier { public int Type, Flags; public void* Resource; public ulong Pad0, Pad1; }
        private struct BufferTensor { public int DataType, Flags; public uint DimCount; public uint* Sizes, Strides; public ulong Total; public uint Align; }
        private struct TypedPtr { public int Type; public void* Desc; }
        private struct GemmDesc { public TypedPtr* A, B, C, Output; public int TransA, TransB; public float Alpha, Beta; public TypedPtr* Activation; }
        private struct MatMulIntDesc { public TypedPtr* A, AZero, B, BZero, Output; }
        private struct BindingProps { public uint Descriptors; public ulong Temporary, Persistent; }
        private struct BufferBinding { public void* Buffer; public ulong Offset, Size; }
        private struct TableDesc { public void* Dispatchable; public ulong Cpu, Gpu; public uint Count; }

        #endregion
    }
}
