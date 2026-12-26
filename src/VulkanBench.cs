using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Topimetro
{
    /// <summary>
    /// Multiplicação de matrizes nas unidades matriciais da GPU (Tensor Cores, XMX, AI Accelerators)
    /// por VK_KHR_cooperative_matrix. O Vulkan vem com o driver de vídeo.
    /// </summary>
    internal sealed unsafe class VulkanBench : IDisposable
    {
        private readonly Stack<Action> _cleanup = new Stack<Action>();
        private readonly List<MatrixConfig> _configs = new List<MatrixConfig>();
        private IntPtr _gpu, _dev, _queue, _cmd;
        private ulong _fence, _setLayout, _layout, _pool;
        private uint _family;
        private int _subgroup;
        private readonly uint[] _memFlags = new uint[32];
        private int _memTypes;

        /// <summary>Abre a GPU; null se ela não oferecer matrizes cooperativas nem (com allowDot) produto escalar INT8.</summary>
        public static VulkanBench TryOpen(GpuInfo gpu, bool allowDot)
        {
            var b = new VulkanBench();
            try { if (b.Open(gpu, allowDot)) return b; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (VulkanException) { }
            b.Dispose();
            return null;
        }

        private bool Open(GpuInfo gpu, bool allowDot)
        {
            IntPtr inst = CreateInstance();
            _cleanup.Push(() => vkDestroyInstance(inst, null));
            uint n = 16; var gpus = stackalloc IntPtr[16];
            Check(vkEnumeratePhysicalDevices(inst, &n, gpus), "vkEnumeratePhysicalDevices");
            // VkPhysicalDeviceProperties tem 824 bytes; aqui só interessam as estruturas encadeadas.
            var props = stackalloc byte[2048];
            for (uint i = 0; i < n && _gpu == IntPtr.Zero; i++)
            {
                for (int z = 0; z < 2048; z++) props[z] = 0;
                var sg = new SubgroupProps { SType = 1000094000 };
                var id = new IdProps { SType = 1000071004, Next = &sg };
                *(int*)props = 1000059001; *(void**)(props + 8) = &id;
                vkGetPhysicalDeviceProperties2(gpus[i], props);
                if (gpu.Uuid != Guid.Empty ? id.Uuid != gpu.Uuid : id.LuidValid == 0 || id.Luid != gpu.Luid) continue;
                if (*(uint*)(props + 16) < (1u << 22 | 3u << 12)) return false;     // precisa de Vulkan 1.3
                _gpu = gpus[i]; _subgroup = (int)sg.Size;
            }
            if (_gpu == IntPtr.Zero) return false;
            bool coop = !(allowDot && IgnoreMatrixUnits) && HasExtension("VK_KHR_cooperative_matrix");

            var f13 = new Features13 { SType = 53 };
            var f12 = new Features12 { SType = 51, Next = &f13 };
            var fc = new FeaturesCoop { SType = 1000506000, Next = &f12 };
            var f2 = new Features2 { SType = 1000059000, Next = coop ? &fc : (void*)&f12 };
            vkGetPhysicalDeviceFeatures2(_gpu, &f2);
            bool int8 = f12.Bits[8] != 0, half = f12.Bits[7] != 0, full = f13.Bits[8] != 0;
            coop = coop && fc.Cooperative != 0 && f12.Bits[41] != 0;
            if (coop) ReadConfigs(inst, int8, half);
            coop = _configs.Count > 0;
            _dot = allowDot && f13.Bits[13] != 0;
            if (!coop && !_dot) return false;

            uint q = 32; var fam = stackalloc QueueFamily[32];
            vkGetPhysicalDeviceQueueFamilyProperties(_gpu, &q, fam);
            // Prefere a fila com gráficos: é a que os drivers mantêm no clock máximo.
            int pick = -1;
            for (int i = 0; i < q; i++) if ((fam[i].Flags & 2) != 0 && (pick < 0 || (fam[i].Flags & 1) != 0 && (fam[pick].Flags & 1) == 0)) pick = i;
            if (pick < 0) return false;
            _family = (uint)pick;

            // Liga só o necessário: recursos como robustBufferAccess custam desempenho.
            f12 = new Features12 { SType = 51, Next = &f13 }; f13 = new Features13 { SType = 53 };
            if (coop) { f12.Bits[7] = half ? 1 : 0; f12.Bits[8] = int8 ? 1 : 0; f12.Bits[41] = 1; }
            f13.Bits[13] = _dot ? 1 : 0; f13.Bits[8] = full ? 1 : 0;
            FullSubgroups = full;
            fc = new FeaturesCoop { SType = 1000506000, Next = &f12, Cooperative = 1 };
            float prio = 1;
            var qi = new QueueInfo { SType = 2, Family = _family, Count = 1, Priorities = &prio };
            fixed (byte* ext = Encoding.ASCII.GetBytes("VK_KHR_cooperative_matrix\0"))
            {
                byte* name = ext;
                var di = new DeviceInfo { SType = 3, Next = coop ? &fc : (void*)&f12, QueueCount = 1, Queues = &qi, ExtCount = coop ? 1u : 0u, Exts = &name };
                IntPtr d;
                Check(vkCreateDevice(_gpu, &di, null, &d), "vkCreateDevice");
                _dev = d;
            }
            _cleanup.Push(() => vkDestroyDevice(_dev, null));
            IntPtr h; vkGetDeviceQueue(_dev, _family, 0, &h); _queue = h;

            var mem = stackalloc uint[130];
            vkGetPhysicalDeviceMemoryProperties(_gpu, mem);
            _memTypes = (int)mem[0];
            for (int i = 0; i < _memTypes; i++) _memFlags[i] = mem[1 + i * 2];

            ulong u;
            var pi = new PoolInfo { SType = 39, Flags = 2, Family = _family };
            Check(vkCreateCommandPool(_dev, &pi, null, &u), "vkCreateCommandPool");
            ulong cmdPool = u; _cleanup.Push(() => vkDestroyCommandPool(_dev, cmdPool, null));
            var ca = new CmdAlloc { SType = 40, Pool = cmdPool, Count = 1 };
            Check(vkAllocateCommandBuffers(_dev, &ca, &h), "vkAllocateCommandBuffers"); _cmd = h;
            var fi = new Simple { SType = 8 };
            Check(vkCreateFence(_dev, &fi, null, &u), "vkCreateFence");
            _fence = u; _cleanup.Push(() => vkDestroyFence(_dev, _fence, null));

            var b = stackalloc LayoutBinding[3];
            for (uint i = 0; i < 3; i++) b[i] = new LayoutBinding { Binding = i, Type = 7, Count = 1, Stages = 32 };
            var li = new SetLayoutInfo { SType = 32, Count = 3, Bindings = b };
            Check(vkCreateDescriptorSetLayout(_dev, &li, null, &u), "vkCreateDescriptorSetLayout");
            _setLayout = u; _cleanup.Push(() => vkDestroyDescriptorSetLayout(_dev, _setLayout, null));
            ulong sl = _setLayout;
            var pl = new PipeLayoutInfo { SType = 30, Count = 1, Sets = &sl };
            Check(vkCreatePipelineLayout(_dev, &pl, null, &u), "vkCreatePipelineLayout");
            _layout = u; _cleanup.Push(() => vkDestroyPipelineLayout(_dev, _layout, null));
            var ps = new PoolSize { Type = 7, Count = 6 };
            var dp = new DescPoolInfo { SType = 33, Flags = 1, MaxSets = 2, Count = 1, Sizes = &ps };
            Check(vkCreateDescriptorPool(_dev, &dp, null, &u), "vkCreateDescriptorPool");
            _pool = u; _cleanup.Push(() => vkDestroyDescriptorPool(_dev, _pool, null));
            return true;
        }

        private bool FullSubgroups, _dot;

        /// <summary>Diagnóstico: força o shader de produto escalar mesmo com unidades matriciais.</summary>
        public static bool IgnoreMatrixUnits { get; set; }
        /// <summary>A última medição foi feita com o shader de produto escalar.</summary>
        public bool UsedDot { get; private set; }

        private static IntPtr CreateInstance()
        {
            var app = new AppInfo { SType = 0, Api = 1u << 22 | 3u << 12 };
            var ici = new InstanceInfo { SType = 1, App = &app };
            IntPtr inst;
            Check(vkCreateInstance(&ici, null, &inst), "vkCreateInstance");
            return inst;
        }

        /// <summary>GPUs vistas pelo Vulkan (no Windows a lista vem do DXGI).</summary>
        /// <param name="software">Inclui renderizadores por CPU, como o llvmpipe; só para testes.</param>
        public static List<GpuInfo> Enumerate(bool software)
        {
            var result = new List<GpuInfo>();
            IntPtr inst = CreateInstance();
            try
            {
                uint n = 16; var gpus = stackalloc IntPtr[16];
                Check(vkEnumeratePhysicalDevices(inst, &n, gpus), "vkEnumeratePhysicalDevices");
                var props = stackalloc byte[2048];
                for (uint i = 0; i < n; i++)
                {
                    for (int z = 0; z < 2048; z++) props[z] = 0;
                    var id = new IdProps { SType = 1000071004 };
                    *(int*)props = 1000059001; *(void**)(props + 8) = &id;
                    vkGetPhysicalDeviceProperties2(gpus[i], props);
                    // apiVersion, driverVersion, vendorID, deviceID, deviceType (4 = CPU), deviceName
                    Guid uuid = id.Uuid;
                    if (*(int*)(props + 32) == 4 && !software || result.Exists(g => g.Uuid == uuid)) continue;
                    result.Add(new GpuInfo { Name = Marshal.PtrToStringAnsi((IntPtr)(props + 36)), Index = (int)i, Uuid = uuid });
                }
            }
            finally { vkDestroyInstance(inst, null); }
            return result;
        }

        private bool HasExtension(string name)
        {
            uint n = 0;
            Check(vkEnumerateDeviceExtensionProperties(_gpu, null, &n, null), "vkEnumerateDeviceExtensionProperties");
            var buf = new byte[n * 260];
            fixed (byte* p = buf)
            {
                Check(vkEnumerateDeviceExtensionProperties(_gpu, null, &n, p), "vkEnumerateDeviceExtensionProperties");
                for (int i = 0; i < n; i++) if (Marshal.PtrToStringAnsi((IntPtr)(p + i * 260)) == name) return true;
            }
            return false;
        }

        private void ReadConfigs(IntPtr inst, bool int8, bool half)
        {
            IntPtr fn;
            fixed (byte* s = Encoding.ASCII.GetBytes("vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR\0")) fn = vkGetInstanceProcAddr(inst, s);
            if (fn == IntPtr.Zero) return;
            var get = (delegate* unmanaged[Stdcall]<IntPtr, uint*, CoopProps*, int>)fn;
            uint n = 0;
            Check(get(_gpu, &n, null), "vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR");
            var list = new CoopProps[n];
            for (int i = 0; i < n; i++) list[i].SType = 1000506001;
            if (n == 0) return;
            fixed (CoopProps* p = list) Check(get(_gpu, &n, p), "vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR");
            foreach (var c in list)
            {
                bool f = half && c.A == 0 && c.B == 0 && c.C == 0 && c.R == 0;
                bool i8 = int8 && c.A == 3 && c.B == 3 && c.C == 5 && c.R == 5;
                if (c.Scope != 3 || c.Saturating != 0 || !(f || i8)) continue;
                uint size = f ? 2u : 1u;
                // O shader lê a memória em unidades de 16 bytes e a matriz tem lado potência de 2.
                if (c.K * size % 16 != 0 || c.N * size % 16 != 0 || !Pow2(c.M) || !Pow2(c.N) || !Pow2(c.K)) continue;
                _configs.Add(new MatrixConfig { M = (int)c.M, N = (int)c.N, K = (int)c.K, Float16 = f });
            }
        }

        private static bool Pow2(uint v) => v > 0 && (v & (v - 1)) == 0;

        public bool Supports(Precision p) => _dot && p == Precision.Int8 || _configs.Exists(c => c.Float16 == (p == Precision.Float16));

        /// <summary>Testa rapidamente as variantes, mede a melhor e confere o resultado.</summary>
        public double Run(Precision prec, bool peak, int n, int samples, double seconds, Action<double> onSample, CancellationToken ct)
        {
            var data = new TestMatrices(prec, n);
            int mark = _cleanup.Count;
            try
            {
                ulong stageSize = Math.Max(data.InBytes * 2, data.OutBytes);
                ulong a = CreateBuffer(data.InBytes, false, out _), b = CreateBuffer(data.InBytes, false, out _);
                ulong c = CreateBuffer(data.OutBytes, false, out _), stage = CreateBuffer(stageSize, true, out ulong stageMem);
                void* map; Check(vkMapMemory(_dev, stageMem, 0, ulong.MaxValue, 0, &map), "vkMapMemory");
                data.Write((byte*)map);
                Begin(); Copy(stage, 0, a, data.InBytes); Copy(stage, data.InBytes, b, data.InBytes); Submit();
                ulong set = CreateSet(a, b, c), dotSet = 0;
                bool dot = _dot && prec == Precision.Int8;
                if (dot)
                {
                    ulong bt = CreateBuffer(data.InBytes, false, out _);
                    data.WriteTransposedB((byte*)map);
                    Begin(); Copy(stage, 0, bt, data.InBytes); Submit();
                    dotSet = CreateSet(a, bt, c);
                }

                double best = 0; MatrixConfig winner = default;
                foreach (var baseCfg in _configs)
                {
                    if (baseCfg.Float16 != data.Float16) continue;
                    foreach (var (r, k) in (peak ? new[] { (2, 2), (4, 4) } : new[] { (2, 2), (4, 4), (8, 4) }))
                    {
                        var cfg = baseCfg; cfg.Peak = peak; cfg.BlockRows = r; cfg.BlockCols = k;
                        double t;
                        try { t = MeasureConfig(cfg, set, data, 0.1, 1, 0.08, null, ct); }
                        catch (VulkanException) { continue; }
                        if (t > best) { best = t; winner = cfg; }
                    }
                }
                if (dot)
                {
                    // Grupos de 8x8 invocações, cada uma com um bloco de C (r x k).
                    // Cada driver traduz melhor uma das duas formas de acumular.
                    foreach (bool acc in new[] { false, true })
                    foreach (var (r, k) in peak ? new[] { (4, 4) } : new[] { (4, 4), (4, 8), (8, 8) })
                    {
                        var cfg = new MatrixConfig { Dot = true, Accumulate = acc, DotRows = r, DotCols = k, Peak = peak, M = 8 * r, N = 8 * k, K = 4, BlockRows = 1, BlockCols = 1 };
                        try
                        {
                            double t = MeasureConfig(cfg, dotSet, data, 0.1, 1, 0.08, null, ct);
                            if (t > best) { best = t; winner = cfg; }
                        }
                        catch (VulkanException) { }
                    }
                }
                if (best == 0) throw new VulkanException(L.T("Nenhuma variante funcionou.", "No variant worked."));

                UsedDot = winner.Dot;
                double result = MeasureConfig(winner, winner.Dot ? dotSet : set, data, 0.6, samples, seconds, onSample, ct);
                Begin(); Copy(c, 0, stage, data.OutBytes); Submit();
                if (winner.Dot && peak) data.VerifyDotPeak((byte*)map, winner.Accumulate);
                else data.Verify((byte*)map, peak ? winner.K : n, peak ? MatrixConfig.PeakRepeats : 1);
                return result;
            }
            finally { while (_cleanup.Count > mark) _cleanup.Pop()(); }
        }

        private double MeasureConfig(MatrixConfig cfg, ulong set, TestMatrices data, double warm, int samples, double seconds, Action<double> onSample, CancellationToken ct)
        {
            ulong pipe = CreatePipeline(cfg, data.N);
            try
            {
                uint x = (uint)(data.N / (cfg.BlockCols * cfg.N)), y = (uint)(data.N / (cfg.BlockRows * cfg.M));
                return GpuLoop.Measure(times =>
                {
                    Begin();
                    vkCmdBindPipeline(_cmd, 1, pipe);
                    ulong s = set;
                    vkCmdBindDescriptorSets(_cmd, 1, _layout, 0, 1, &s, 0, null);
                    for (int i = 0; i < times; i++) { vkCmdDispatch(_cmd, x, y, 1); Barrier(); }
                    return Submit();
                }, OpsFor(cfg, data), warm, samples, seconds, onSample, ct);
            }
            finally { vkDestroyPipeline(_dev, pipe, null); }
        }

        private static double OpsFor(MatrixConfig c, TestMatrices d)
        {
            if (!c.Peak) return d.Ops;
            // (n/4)² invocações, 8 acumuladores, 4 MACs por instrução.
            if (c.Dot) return 2.0 * (d.N / 4) * (d.N / 4) * 8 * 4 * MatrixConfig.DotUnroll * MatrixConfig.PeakRepeats;
            // Blocos que cobrem C (n x n), cada um repetindo A[M,K] x B[K,N].
            return 2.0 * d.N * d.N * c.K * MatrixConfig.PeakRepeats;
        }

        private ulong CreatePipeline(MatrixConfig cfg, int n)
        {
            uint[] code = VulkanShader.Build(cfg, n, _subgroup);
            ulong module, pipe;
            fixed (uint* p = code)
            {
                var mi = new ModuleInfo { SType = 16, Size = (UIntPtr)(uint)(code.Length * 4), Code = p };
                Check(vkCreateShaderModule(_dev, &mi, null, &module), "vkCreateShaderModule");
            }
            try
            {
                fixed (byte* main = Encoding.ASCII.GetBytes("main\0"))
                {
                    var ci = new ComputeInfo { SType = 29, Layout = _layout, BaseIndex = -1 };
                    ci.Stage = new StageInfo { SType = 18, Flags = FullSubgroups && !cfg.Dot ? 2u : 0u, Stage = 32, Module = module, Name = main };
                    Check(vkCreateComputePipelines(_dev, 0, 1, &ci, null, &pipe), "vkCreateComputePipelines");
                }
            }
            finally { vkDestroyShaderModule(_dev, module, null); }
            return pipe;
        }

        private ulong CreateSet(ulong a, ulong b, ulong c)
        {
            ulong set, sl = _setLayout;
            var ai = new SetAlloc { SType = 34, Pool = _pool, Count = 1, Layouts = &sl };
            Check(vkAllocateDescriptorSets(_dev, &ai, &set), "vkAllocateDescriptorSets");
            ulong copy = set;
            _cleanup.Push(() => { ulong s = copy; vkFreeDescriptorSets(_dev, _pool, 1, &s); });
            var bi = stackalloc BufInfo[3];
            var w = stackalloc WriteSet[3];
            ulong[] bufs = { a, b, c };
            for (int i = 0; i < 3; i++)
            {
                bi[i] = new BufInfo { Buffer = bufs[i], Range = ulong.MaxValue };
                w[i] = new WriteSet { SType = 35, Set = set, Binding = (uint)i, Count = 1, Type = 7, Buffers = &bi[i] };
            }
            vkUpdateDescriptorSets(_dev, 3, w, 0, null);
            return set;
        }

        private ulong CreateBuffer(ulong size, bool host, out ulong memory)
        {
            ulong buf, mem;
            var bi = new BufferInfo { SType = 12, Size = size, Usage = 1 | 2 | 32 };
            Check(vkCreateBuffer(_dev, &bi, null, &buf), "vkCreateBuffer");
            ulong ownedBuf = buf;
            _cleanup.Push(() => vkDestroyBuffer(_dev, ownedBuf, null));
            MemReq req; vkGetBufferMemoryRequirements(_dev, buf, &req);
            // Leitura pela CPU: memória com cache quando existir.
            uint[] wanted = host ? new uint[] { 14, 6 } : new uint[] { 1, 0 };
            int type = -1;
            foreach (uint f in wanted)
                for (int i = 0; i < _memTypes && type < 0; i++)
                    if ((req.Types >> i & 1) != 0 && (_memFlags[i] & f) == f) type = i;
            if (type < 0) throw new VulkanException(L.T("Sem memória adequada.", "No suitable memory."));
            var ma = new MemAlloc { SType = 5, Size = req.Size, Type = (uint)type };
            Check(vkAllocateMemory(_dev, &ma, null, &mem), "vkAllocateMemory");
            ulong ownedMem = mem;
            _cleanup.Push(() => vkFreeMemory(_dev, ownedMem, null));
            Check(vkBindBufferMemory(_dev, buf, mem, 0), "vkBindBufferMemory");
            memory = mem;
            return buf;
        }

        private void Begin()
        {
            var bi = new Begin1 { SType = 42, Flags = 1 };
            Check(vkBeginCommandBuffer(_cmd, &bi), "vkBeginCommandBuffer");
        }

        private void Copy(ulong src, ulong srcAt, ulong dst, ulong size)
        {
            var r = stackalloc ulong[3] { srcAt, 0, size };
            vkCmdCopyBuffer(_cmd, src, dst, 1, r);
            Barrier();
        }

        private void Barrier()
        {
            // Tudo que foi escrito fica visível para os próximos shaders, cópias e para a CPU.
            var mb = new MemBarrier { SType = 46, Src = 0x40 | 0x1000, Dst = 0x20 | 0x40 | 0x800 | 0x1000 | 0x2000 };
            vkCmdPipelineBarrier(_cmd, 0x800 | 0x1000, 0x800 | 0x1000 | 0x4000, 0, 1, &mb, 0, null, 0, null);
        }

        private double Submit()
        {
            Check(vkEndCommandBuffer(_cmd), "vkEndCommandBuffer");
            IntPtr c = _cmd; ulong f = _fence;
            var si = new SubmitInfo { SType = 4, CmdCount = 1, Cmds = &c };
            long t0 = Stopwatch.GetTimestamp();
            Check(vkQueueSubmit(_queue, 1, &si, _fence), "vkQueueSubmit");
            Check(vkWaitForFences(_dev, 1, &f, 1, ulong.MaxValue), "vkWaitForFences");
            double s = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            Check(vkResetFences(_dev, 1, &f), "vkResetFences");
            return s;
        }

        public void Dispose()
        {
            while (_cleanup.Count > 0) _cleanup.Pop()();
        }

        private static void Check(int r, string what)
        {
            if (r < 0) throw new VulkanException($"{what}: {L.T("falhou", "failed")} ({r}).");
        }

        #region Declarações

        #if NETFRAMEWORK
        private const string Vk = "vulkan-1.dll";
#else
        private const string Vk = "vulkan";
        static VulkanBench() => NativeLibrary.SetDllImportResolver(typeof(VulkanBench).Assembly, (name, asm, path) =>
            name != Vk ? IntPtr.Zero : NativeLibrary.Load(OperatingSystem.IsWindows() ? "vulkan-1.dll" : "libvulkan.so.1"));
#endif
        [DllImport(Vk)] private static extern int vkCreateInstance(InstanceInfo* i, void* a, IntPtr* o);
        [DllImport(Vk)] private static extern void vkDestroyInstance(IntPtr i, void* a);
        [DllImport(Vk)] private static extern IntPtr vkGetInstanceProcAddr(IntPtr i, byte* n);
        [DllImport(Vk)] private static extern int vkEnumeratePhysicalDevices(IntPtr i, uint* n, IntPtr* o);
        [DllImport(Vk)] private static extern void vkGetPhysicalDeviceProperties2(IntPtr g, void* p);
        [DllImport(Vk)] private static extern void vkGetPhysicalDeviceFeatures2(IntPtr g, Features2* p);
        [DllImport(Vk)] private static extern void vkGetPhysicalDeviceQueueFamilyProperties(IntPtr g, uint* n, QueueFamily* p);
        [DllImport(Vk)] private static extern void vkGetPhysicalDeviceMemoryProperties(IntPtr g, uint* p);
        [DllImport(Vk)] private static extern int vkEnumerateDeviceExtensionProperties(IntPtr g, byte* layer, uint* n, byte* p);
        [DllImport(Vk)] private static extern int vkCreateDevice(IntPtr g, DeviceInfo* i, void* a, IntPtr* o);
        [DllImport(Vk)] private static extern void vkDestroyDevice(IntPtr d, void* a);
        [DllImport(Vk)] private static extern void vkGetDeviceQueue(IntPtr d, uint f, uint i, IntPtr* o);
        [DllImport(Vk)] private static extern int vkCreateCommandPool(IntPtr d, PoolInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyCommandPool(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkAllocateCommandBuffers(IntPtr d, CmdAlloc* i, IntPtr* o);
        [DllImport(Vk)] private static extern int vkCreateFence(IntPtr d, Simple* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyFence(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkWaitForFences(IntPtr d, uint n, ulong* f, uint all, ulong t);
        [DllImport(Vk)] private static extern int vkResetFences(IntPtr d, uint n, ulong* f);
        [DllImport(Vk)] private static extern int vkCreateDescriptorSetLayout(IntPtr d, SetLayoutInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyDescriptorSetLayout(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkCreatePipelineLayout(IntPtr d, PipeLayoutInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyPipelineLayout(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkCreateDescriptorPool(IntPtr d, DescPoolInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyDescriptorPool(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkAllocateDescriptorSets(IntPtr d, SetAlloc* i, ulong* o);
        [DllImport(Vk)] private static extern int vkFreeDescriptorSets(IntPtr d, ulong p, uint n, ulong* s);
        [DllImport(Vk)] private static extern void vkUpdateDescriptorSets(IntPtr d, uint n, WriteSet* w, uint c, void* p);
        [DllImport(Vk)] private static extern int vkCreateShaderModule(IntPtr d, ModuleInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyShaderModule(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkCreateComputePipelines(IntPtr d, ulong cache, uint n, ComputeInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyPipeline(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkCreateBuffer(IntPtr d, BufferInfo* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkDestroyBuffer(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern void vkGetBufferMemoryRequirements(IntPtr d, ulong b, MemReq* r);
        [DllImport(Vk)] private static extern int vkAllocateMemory(IntPtr d, MemAlloc* i, void* a, ulong* o);
        [DllImport(Vk)] private static extern void vkFreeMemory(IntPtr d, ulong h, void* a);
        [DllImport(Vk)] private static extern int vkBindBufferMemory(IntPtr d, ulong b, ulong m, ulong o);
        [DllImport(Vk)] private static extern int vkMapMemory(IntPtr d, ulong m, ulong o, ulong s, uint f, void** p);
        [DllImport(Vk)] private static extern int vkBeginCommandBuffer(IntPtr c, Begin1* i);
        [DllImport(Vk)] private static extern int vkEndCommandBuffer(IntPtr c);
        [DllImport(Vk)] private static extern void vkCmdBindPipeline(IntPtr c, int bp, ulong p);
        [DllImport(Vk)] private static extern void vkCmdBindDescriptorSets(IntPtr c, int bp, ulong l, uint first, uint n, ulong* s, uint dn, uint* d);
        [DllImport(Vk)] private static extern void vkCmdDispatch(IntPtr c, uint x, uint y, uint z);
        [DllImport(Vk)] private static extern void vkCmdCopyBuffer(IntPtr c, ulong s, ulong d, uint n, ulong* r);
        [DllImport(Vk)] private static extern void vkCmdPipelineBarrier(IntPtr c, uint s, uint d, uint f, uint n, MemBarrier* m, uint bn, void* b, uint im, void* i);
        [DllImport(Vk)] private static extern int vkQueueSubmit(IntPtr q, uint n, SubmitInfo* s, ulong f);

#pragma warning disable CS0649 // campos preenchidos pelo driver ou deixados em zero de propósito
        private struct AppInfo { public int SType; public void* Next; public byte* Name; public uint Ver; public byte* Engine; public uint EngineVer, Api; }
        private struct InstanceInfo { public int SType; public void* Next; public uint Flags; public AppInfo* App; public uint LayerCount; public byte** Layers; public uint ExtCount; public byte** Exts; }
        private struct IdProps { public int SType; public void* Next; public fixed byte Uuids[32]; private uint _luidLow; private int _luidHigh; public uint NodeMask, LuidValid; public Guid Uuid { get { fixed (byte* p = Uuids) return *(Guid*)p; } } public long Luid => (long)_luidHigh << 32 | _luidLow; }
        private struct SubgroupProps { public int SType; public void* Next; public uint Size, Stages, Ops, Quad; }
        private struct Features2 { public int SType; public void* Next; public fixed int Bits[56]; }
        private struct Features12 { public int SType; public void* Next; public fixed int Bits[48]; }
        private struct Features13 { public int SType; public void* Next; public fixed int Bits[16]; }
        private struct FeaturesCoop { public int SType; public void* Next; public int Cooperative, Robust; }
        private struct CoopProps { public int SType; public void* Next; public uint M, N, K; public int A, B, C, R, Saturating, Scope; }
        private struct QueueFamily { public uint Flags, Count, Stamp, W, H, D; }
        private struct QueueInfo { public int SType; public void* Next; public uint Flags, Family, Count; public float* Priorities; }
        private struct DeviceInfo { public int SType; public void* Next; public uint Flags, QueueCount; public QueueInfo* Queues; public uint LayerCount; public byte** Layers; public uint ExtCount; public byte** Exts; public void* Features; }
        private struct PoolInfo { public int SType; public void* Next; public uint Flags, Family; }
        private struct CmdAlloc { public int SType; public void* Next; public ulong Pool; public int Level; public uint Count; }
        private struct Simple { public int SType; public void* Next; public uint Flags; }
        private struct LayoutBinding { public uint Binding; public int Type; public uint Count, Stages; public void* Samplers; }
        private struct SetLayoutInfo { public int SType; public void* Next; public uint Flags, Count; public LayoutBinding* Bindings; }
        private struct PipeLayoutInfo { public int SType; public void* Next; public uint Flags, Count; public ulong* Sets; public uint PushCount; public void* Push; }
        private struct PoolSize { public int Type; public uint Count; }
        private struct DescPoolInfo { public int SType; public void* Next; public uint Flags, MaxSets, Count; public PoolSize* Sizes; }
        private struct SetAlloc { public int SType; public void* Next; public ulong Pool; public uint Count; public ulong* Layouts; }
        private struct BufInfo { public ulong Buffer, Offset, Range; }
        private struct WriteSet { public int SType; public void* Next; public ulong Set; public uint Binding, Element, Count; public int Type; public void* Images; public BufInfo* Buffers; public void* Views; }
        private struct ModuleInfo { public int SType; public void* Next; public uint Flags; public UIntPtr Size; public uint* Code; }
        private struct StageInfo { public int SType; public void* Next; public uint Flags, Stage; public ulong Module; public byte* Name; public void* Spec; }
        private struct ComputeInfo { public int SType; public void* Next; public uint Flags; public StageInfo Stage; public ulong Layout, Base; public int BaseIndex; }
        private struct BufferInfo { public int SType; public void* Next; public uint Flags; public ulong Size; public uint Usage; public int Sharing; public uint FamCount; public uint* Fams; }
        private struct MemReq { public ulong Size, Align; public uint Types; }
        private struct MemAlloc { public int SType; public void* Next; public ulong Size; public uint Type; }
        private struct Begin1 { public int SType; public void* Next; public uint Flags; public void* Inherit; }
        private struct MemBarrier { public int SType; public void* Next; public uint Src, Dst; }
        private struct SubmitInfo { public int SType; public void* Next; public uint WaitCount; public ulong* Waits; public uint* Stages; public uint CmdCount; public IntPtr* Cmds; public uint SigCount; public ulong* Sigs; }
#pragma warning restore CS0649

        #endregion
    }

    internal sealed class VulkanException : Exception
    {
        public VulkanException(string m) : base(m) { }
    }
}
