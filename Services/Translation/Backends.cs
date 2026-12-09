using Sdcb.HyMT2Sharp.Backends;
using Sdcb.HyMT2Sharp.Backends.Vulkan;
using Sdcb.HyMT2Sharp.Model;

namespace LocalLingo.Services.Translation;

/// <summary>
/// HyMT2Sharp 的计算后端选择。只有两档：CPU（自带 AVX2 / AVX-512 内核）和 Vulkan。
/// 和原来 llama.cpp 那套不一样，这里没有"卸载多少层到显卡"的概念——模型要么整个在显存里，要么整个在内存里。
/// </summary>
internal static class Backends
{
    private static readonly Lazy<bool> VulkanProbe = new(() => VulkanBackend.IsSupported());

    /// <summary>本机有没有能做 fp16 KV 的 Vulkan 设备。探测本身很轻，只枚举设备。</summary>
    public static bool VulkanAvailable => VulkanProbe.Value;

    /// <summary>按设置创建后端，返回 null 表示纯 CPU。后端归模型所有：加载失败时模型自己会释放它。</summary>
    public static IComputeBackend? Create(string preference) =>
        BackendFactory.Create(string.IsNullOrWhiteSpace(preference) ? "auto" : preference);

    public static string Label(IComputeBackend? backend) => backend?.Name switch
    {
        "vulkan" => "Vulkan GPU",
        "metal" => "Metal GPU",
        null => "CPU",
        var other => other
    };
}
