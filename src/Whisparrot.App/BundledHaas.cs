using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.App;

/// <summary>exe に埋め込んだ Haas ランタイム資産（<c>haas/…</c>）の入口。</summary>
internal static class BundledHaas
{
    public static INativeResourceSource Resources { get; } = new AssemblyResourceSource(typeof(BundledHaas).Assembly, HaasAssets.ResourcePrefix);

    /// <summary>設定画面の第三者通知用。製品と同じ供給元の並び（環境変数 → exe 隣 → 同梱）で資産の <c>licenses/</c> を読む。</summary>
    public static HaasNotices Notices() =>
        new(HaasAssets.CreateDefaultSource(NativeRuntime.CurrentRid(), Resources, Environment.GetEnvironmentVariable(HaasAssets.OverrideEnvironmentVariable), Whisparrot.Infrastructure.AppPaths.AppDirectory),
            NativeRuntime.CurrentRid());
}
