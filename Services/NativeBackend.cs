using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using LLama.Native;

namespace LocalLingo.Services;

/// <summary>
/// llama.cpp 原生库加载。
/// LLamaSharp 把 dll 放在 runtimes/win-x64/native/{avx,avx2,avx512,noavx,vulkan,cuda12,...} 子目录，
/// Windows 默认不会到 dll 所在目录找依赖，必须先指定搜索目录并按依赖顺序预加载。
/// GPU 层数 &gt; 0 时优先用 GPU 后端（CUDA / Vulkan），没有可用的才回落 CPU。
/// </summary>
internal static class NativeBackend
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    private const uint LoadWithAlteredSearchPath = 0x00000008;

    private static readonly string[] Libraries =
    {
        "ggml-base.dll", "ggml-vulkan.dll", "ggml-cuda.dll", "ggml-cpu.dll", "ggml.dll", "llama.dll", "mtmd.dll"
    };

    private static bool _prepared;

    /// <summary>实际生效的后端，例如 "CUDA 13 GPU" / "Vulkan GPU" / "CPU AVX2"。</summary>
    public static string Label { get; private set; } = "";

    /// <summary>当前进程是否跑在 GPU 后端上。</summary>
    public static bool IsGpu { get; private set; }

    public static bool IsPrepared => _prepared;

    /// <summary>生效后端对应的目录名（cuda13 / vulkan / avx2 …），用于日志和对比测试。</summary>
    public static string BackendDir { get; private set; } = "";

    /// <summary>实际交给 LLamaSharp 的 llama.dll 完整路径，排查原生加载问题时看它。</summary>
    public static string LibraryPath { get; private set; } = "";

    /// <summary>
    /// CPU 特性快照。avx512 那份库吃 ILLEGAL_INSTRUCTION 时，光看「后端=CPU AVX512」
    /// 分不清到底是哪条扩展缺，把判断依据直接落盘。
    /// </summary>
    public static string CpuFeatures { get; } =
        $"{Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")} | " +
        $"avx512f={Avx512F.IsSupported} bw={Avx512BW.IsSupported} dq={Avx512DQ.IsSupported} " +
        $"cd={Avx512CD.IsSupported} avx2={Avx2.IsSupported}";

    /// <summary>
    /// 环境变量 LOCALLINGO_BACKEND 可以强制指定后端（cuda13 / cuda12 / vulkan / cpu / avx2 …），
    /// 只影响调试与压测，正式运行不设即可。
    /// </summary>
    private static string? ForcedBackend =>
        Environment.GetEnvironmentVariable("LOCALLINGO_BACKEND")?.Trim().ToLowerInvariant() is { Length: > 0 } v
            ? v
            : null;

    /// <summary>准备原生库。一个进程只能选一次后端，切换需要重启程序。</summary>
    public static void Prepare(int gpuLayerCount)
    {
        if (_prepared) return;
        _prepared = true;

        try
        {
            var root = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
            if (!Directory.Exists(root)) return;

            var forced = ForcedBackend;

            if (gpuLayerCount > 0 && forced != "cpu")
            {
                foreach (var (dirName, label, prerequisite) in GpuBackends())
                {
                    if (forced != null && forced != dirName) continue;

                    var dir = Path.Combine(root, dirName);
                    if (!Directory.Exists(dir)) continue;

                    // 先把后端目录设成 DLL 搜索目录：cublas64_*.dll 这类运行时即使只跟后端放在一起也能解析到
                    SetDllDirectory(dir);

                    if (!PrerequisitePresent(prerequisite, dir)) continue;

                    if (Load(dir))
                    {
                        IsGpu = true;
                        Label = label;
                        BackendDir = dirName;
                        PinLibrary(dir);
                        return;
                    }
                }
            }

            var cpuDir = Path.Combine(root, forced is "avx" or "avx2" or "avx512" or "noavx" ? forced : DetectInstructionSet());
            if (!Directory.Exists(cpuDir)) cpuDir = Path.Combine(root, "noavx");

            if (Directory.Exists(cpuDir) && Load(cpuDir))
            {
                BackendDir = Path.GetFileName(cpuDir);
                Label = "CPU " + BackendDir.ToUpperInvariant();
                PinLibrary(cpuDir);
            }
        }
        catch
        {
            // 预加载失败时交给 LLamaSharp 自己再找一次
        }
    }

    /// <summary>
    /// 把 LLamaSharp 的加载器钉在我们选定的那份库上。
    ///
    /// NativeApi 的静态构造里会装一个 DllImportResolver，自己按 AVX 等级去挑
    /// runtimes\win-x64\native\{avx512,avx2,…} 下的 llama.dll；而各后端目录里的
    /// ggml-base / ggml 是不同构建（cuda13 那份 649 KB，CPU 那几份 666 KB），
    /// 同名不同路径的 DLL 在 Windows 上可以同时映射两份，于是 llama_backend_init
    /// 会看到两套互不认识的 backend registry，直接 0xC0000005。
    ///
    /// 所以预加载完必须显式告诉它用哪个文件，别让它再挑一个。
    /// </summary>
    private static void PinLibrary(string dir)
    {
        var llama = Path.Combine(dir, "llama.dll");
        if (!File.Exists(llama)) return;

        var mtmd = Path.Combine(dir, "mtmd.dll");
        try
        {
            NativeLibraryConfig.All.WithLibrary(llama, File.Exists(mtmd) ? mtmd : null);
            LibraryPath = llama;
        }
        catch (InvalidOperationException)
        {
            // LibraryHasLoaded 已经是 true（NativeApi 静态构造跑过了），配置改不动。
            // 这时只能指望预加载顺序恰好一致，留个标记方便从日志里认出来。
            LibraryPath = "(已锁定) " + llama;
        }
    }

    /// <summary>是否有可用的 GPU 后端（原生库目录存在 + 运行时依赖存在）。</summary>
    public static bool HasGpuBackend()
    {
        try
        {
            var root = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
            if (!Directory.Exists(root)) return false;

            return GpuBackends().Any(x =>
            {
                var dir = Path.Combine(root, x.Dir);
                return Directory.Exists(dir) && PrerequisitePresent(x.Prerequisite, dir);
            });
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<(string Dir, string Label, string Prerequisite)> GpuBackends()
    {
        yield return ("cuda13", "CUDA 13 GPU", "cublas64_13.dll");
        yield return ("cuda12", "CUDA 12 GPU", "cublas64_12.dll");
        yield return ("vulkan", "Vulkan GPU", "vulkan-1.dll");
        yield return ("hip", "ROCm GPU", "");
    }

    private static bool PrerequisitePresent(string dll, string dir)
    {
        if (string.IsNullOrEmpty(dll)) return true;

        // 系统里装了运行时就直接用；没装的话看它是不是跟后端 dll 放在同一个目录（SetDllDirectory 之后能解析到）
        return LoadLibrary(dll) != IntPtr.Zero || File.Exists(Path.Combine(dir, dll));
    }

    /// <summary>按依赖顺序加载目录里的原生库，返回是否成功。</summary>
    private static bool Load(string dir)
    {
        var llama = Path.Combine(dir, "llama.dll");
        if (!File.Exists(llama)) return false;

        // 先探 llama.dll：它会按自身目录解析 ggml 等依赖，加载失败说明这套后端不可用
        if (LoadLibraryEx(llama, IntPtr.Zero, LoadWithAlteredSearchPath) == IntPtr.Zero) return false;

        SetDllDirectory(dir);

        foreach (var name in Libraries)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                LoadLibraryEx(path, IntPtr.Zero, LoadWithAlteredSearchPath);
            }
        }

        return true;
    }

    /// <summary>
    /// 模型加载完、llama.cpp 报出实际 offload 层数后校准一次。
    /// Prepare 只证明 dll 能加载；cublas 装上了但驱动太老时，ggml_cuda_init 会失败并把层全留在 CPU，
    /// 这时状态栏要是还显示 CUDA 就是骗人。
    /// </summary>
    public static void ConfirmOffload(int offloadedLayers)
    {
        if (offloadedLayers > 0) return;

        IsGpu = false;
        BackendDir = "";
        Label = Label.Length > 0 ? "CPU（GPU 后端初始化失败）" : "CPU";
    }

    private static string DetectInstructionSet()
    {
        // 默认走 avx2，不自动选 avx512。
        //
        // llama.cpp 的 avx512 那份用的是较新的 EVEX 指令（实测在只支持 AVX512F+BW+DQ 的
        // CPU 上，llama_backend_init 阶段直接 ILLEGAL_INSTRUCTION，进程当场没，连日志都留不下）。
        // .NET 的 Avx512F/BW/DQ 只覆盖了这几个特性位，查不到 AVX512-FP16 / VNNI / VBMI，
        // 所以「特性位齐全」推不出「这份库能跑」。zen4 缺 FP16、不少至强缺 VNNI，都是这个坑。
        //
        // avx2 与 avx512 在 1.8B Q8 上实测差 10% 上下，AVX512 还有降频抵消一部分，
        // 不值得拿「双击没反应」去换。想试可以设 LOCALLINGO_BACKEND=avx512。
        if (Avx2.IsSupported) return "avx2";
        if (Avx.IsSupported) return "avx";
        return "noavx";
    }
}
