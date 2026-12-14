namespace GTA6Box.Client.App.Ui;

/// <summary>参数定义：名称、可选值、影响说明（右列常显，不藏进问号）。</summary>
public sealed class ParamDef
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string[] Values { get; init; } = Array.Empty<string>();
    public string Impact { get; init; } = "";
    public string? Group { get; init; }
}

public static class ParamDefs
{
    /// <summary>一期参数集：一屏看完，取舍写在右侧。</summary>
    public static readonly ParamDef[] All =
    {
        new()
        {
            Key = "upscaler_mode", Name = "超分模式",
            Values = new[] { "native", "quality", "balanced", "performance", "ultra performance" },
            Impact = "越靠前越清楚、越卡；8G 卡选 performance",
        },
        new()
        {
            Key = "frame_generation", Name = "帧生成",
            Values = new[] { "off", "2x", "3x", "4x" },
            Impact = "插帧提升观感，代价是输入延迟；基础帧低于 30 会出伪影",
        },
        new()
        {
            Key = "frame_rate", Name = "帧率上限",
            Values = new[] { "1000", "60", "120", "30" },
            Impact = "不限帧波动大，锁 60 更稳；只有能稳定 60 才选 120",
        },
        new()
        {
            Key = "resolution", Name = "输出分辨率",
            Values = new[] { "1920x1080", "2560x1440", "1664x936", "1280x720" },
            Impact = "8G 显存封顶 1080p；掉分辨率先切窗口化",
        },
        new()
        {
            Key = "upscaler_sharpening", Name = "超分锐化",
            Values = new[] { "0.2", "0.3", "0.4", "0.5", "off" },
            Impact = "治糊用，超过 0.5 会把噪点一起放大，出现满屏颗粒",
        },
        new()
        {
            Key = "texture_quality", Name = "纹理品质",
            Values = new[] { "low", "medium", "high", "ultra" },
            Impact = "吃显存最多的一项；8G 卡开高会爆显存、模型变乱块",
        },
        new()
        {
            Key = "texture_streaming_quality", Name = "纹理流式加载",
            Values = new[] { "default", "low" },
            Impact = "设低会省显存，但地图缩略图和远处贴图会缺",
        },
        new()
        {
            Key = "rt_directional_shadows", Name = "光追太阳阴影",
            Values = new[] { "default", "low", "medium", "high" },
            Impact = "最吃 GPU 的一项；帧数不够先关它，画面差别不大",
        },
        new()
        {
            Key = "object_detail_distance", Name = "物体细节距离",
            Values = new[] { "0.35", "0.5", "0.75", "1" },
            Impact = "直接减少每帧绘制量，帧数提升最明显，代价是远处物件提前消失",
        },
        new()
        {
            Key = "small_cull_threshold", Name = "小物体剔除阈值",
            Values = new[] { "2", "4", "1", "0" },
            Impact = "小物件不画，帧数提升明显；调大后场景会变空",
        },
        new()
        {
            Key = "grass_lod", Name = "草地细节距离",
            Values = new[] { "0.35", "0.5", "0.75", "1" },
            Impact = "野外帧数的关键项，调低后远处草地变稀疏",
        },
        new()
        {
            Key = "reflection_quality", Name = "反射品质",
            Values = new[] { "low", "medium", "high" },
            Impact = "夜景和湿地面吃性能，一般 low 就够",
        },
    };

    public static ParamDef? Find(string key) => All.FirstOrDefault(d => d.Key == key);
}
