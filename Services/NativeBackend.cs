using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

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

    /// <summary>实际生效的后端，例如 "Vulkan GPU" / "CPU AVX2"。</summary>
    public static string Label { get; private set; } = "";

    /// <summary>当前进程是否跑在 GPU 后端上。</summary>
    public static bool IsGpu { get; private set; }

    public static bool IsPrepared => _prepared;

    /// <summary>准备原生库。一个进程只能选一次后端，切换需要重启程序。</summary>
    public static void Prepare(int gpuLayerCount)
    {
        if (_prepared) return;
        _prepared = true;

        try
        {
            var root = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
            if (!Directory.Exists(root)) return;

            if (gpuLayerCount > 0)
            {
                foreach (var (dirName, label, prerequisite) in GpuBackends())
                {
                    var dir = Path.Combine(root, dirName);
                    if (!Directory.Exists(dir)) continue;
                    if (!PrerequisitePresent(prerequisite)) continue;

                    if (Load(dir))
                    {
                        IsGpu = true;
                        Label = label;
                        return;
                    }
                }
            }

            var cpuDir = Path.Combine(root, DetectInstructionSet());
            if (!Directory.Exists(cpuDir)) cpuDir = Path.Combine(root, "noavx");

            if (Directory.Exists(cpuDir) && Load(cpuDir))
            {
                Label = "CPU " + Path.GetFileName(cpuDir).ToUpperInvariant();
            }
        }
        catch
        {
            // 预加载失败时交给 LLamaSharp 自己再找一次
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
                Directory.Exists(Path.Combine(root, x.Dir)) && PrerequisitePresent(x.Prerequisite));
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<(string Dir, string Label, string Prerequisite)> GpuBackends()
    {
        yield return ("cuda12", "CUDA 12 GPU", "cublas64_12.dll");
        yield return ("cuda13", "CUDA 13 GPU", "cublas64_13.dll");
        yield return ("vulkan", "Vulkan GPU", "vulkan-1.dll");
        yield return ("hip", "ROCm GPU", "");
    }

    private static bool PrerequisitePresent(string dll)
    {
        if (string.IsNullOrEmpty(dll)) return true;

        // 只是确认运行时在不在，加载系统 dll 没有副作用
        return LoadLibrary(dll) != IntPtr.Zero;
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

    private static string DetectInstructionSet()
    {
        if (Avx512F.IsSupported) return "avx512";
        if (Avx2.IsSupported) return "avx2";
        if (Avx.IsSupported) return "avx";
        return "noavx";
    }
}
