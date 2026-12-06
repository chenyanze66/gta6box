using System.Text;

namespace GTA6Box.Client.Core;

/// <summary>
/// 按硬件生成/维护 darner-settings.txt：
/// 1) 用户自己的设置在 data\user-settings\darner-settings.txt，永不被更新覆盖
/// 2) 启动游戏前把它套用到 payload 里，游戏读到的是适配这台机器的参数
/// 3) 用户按 F1 在游戏里改过（文件变新），启动前先同步回用户设置
/// </summary>
public static class SettingsProfile
{
    public const string FileName = "darner-settings.txt";

    public static string UserPath(string root)
        => Path.Combine(root, "data", "user-settings", FileName);

    /// <summary>没有用户设置就按硬件生成一份。</summary>
    public static string Ensure(string root)
    {
        var path = UserPath(root);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            var hw = HardwareDetect.Detect(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Build(hw), new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>按显卡品牌/显存/分辨率给出一套参数（键名和游戏里 F1 菜单一致）。</summary>
    public static string Build(HardwareDetect.Info hw)
    {
        var vendor = hw.Vendor;
        var vram = hw.VramMb;
        var weak = vram > 0 && vram < 8000;

        var fgType = vendor switch
        {
            "nvidia" => "dlss",
            "amd" => "fsr",
            "intel" => "xess",
            _ => "fsr",
        };
        // 内部分辨率不能超过显示器：1080p 屏就给 1080to1440，别硬拉 4K
        var res = hw.Width >= 2560 ? "1440to2160" : hw.Width >= 1600 ? "1080to1440" : "720to1080";
        if (weak && res == "1440to2160") res = "1080to1440";
        else if (weak && res == "1080to1440") res = "720to1080";
        var texture = vram >= 12000 ? "high" : vram >= 8000 ? "half" : "low";
        var preset = vram >= 12000 ? "medium" : "low";
        var frameGen = vram >= 12000 ? 4 : 2;
        var fps = vendor == "nvidia" && vram >= 12000 ? "1000" : "120";

        var sb = new StringBuilder();
        sb.AppendLine("# 由 GTA6Box 按本机硬件生成（" + hw.Describe() + "）");
        sb.AppendLine("# 想改就改这个文件，或者进游戏按 F1 调完退出，客户端会把改动同步回来。");
        sb.AppendLine("DARNER_MENU_CONSOLE=series-s");
        sb.AppendLine("DARNER_MENU_RES=" + res);
        sb.AppendLine("DARNER_MENU_RT=off");
        sb.AppendLine("DARNER_AMBIENT=0.8");
        sb.AppendLine("DARNER_AMBIENT_AIR=1");
        sb.AppendLine("DARNER_AMBIENT_SPECULAR=1");
        sb.AppendLine("DARNER_MENU_FPS=" + fps);
        sb.AppendLine("DARNER_MENU_SETTINGS_VERSION=2");
        sb.AppendLine("DARNER_MOUSE_SENS=0.015");
        sb.AppendLine("DARNER_PROMPTS=xbox");
        sb.AppendLine("DARNER_TEXTURE_QUALITY=" + texture);
        sb.AppendLine("DARNER_DLSS_PRESET=auto");
        sb.AppendLine("DARNER_MENU_DLSS=" + (vendor == "nvidia" ? "performance" : "off"));
        sb.AppendLine("DARNER_MENU_PRESET=" + preset);
        sb.AppendLine("DARNER_SHARPENER=cas");
        sb.AppendLine("DARNER_MENU_FRAMEGEN=" + frameGen);
        sb.AppendLine("DARNER_MENU_FG_TYPE=" + fgType);
        sb.AppendLine("DARNER_MOVIE_GATE=1");
        return sb.ToString();
    }

    /// <summary>启动前把用户设置套进 payload；payload 里的更新则先回收（用户按 F1 改过的情况）。</summary>
    public static string? ApplyToPayload(string root, string payloadDir, Action<string>? log = null)
    {
        try
        {
            var user = UserPath(root);
            if (!File.Exists(user)) Ensure(root);
            if (!File.Exists(user)) return null;

            var vic = Path.Combine(payloadDir, "VIctory-RTX", FileName);
            var rootCopy = Path.Combine(payloadDir, FileName);

            // 用户可能在游戏里按 F1 改过 -> payload 里的文件比用户设置新，就先把改动收回来
            foreach (var target in new[] { vic, rootCopy })
            {
                if (!File.Exists(target)) continue;
                if (new FileInfo(target).LastWriteTimeUtc > new FileInfo(user).LastWriteTimeUtc)
                {
                    File.Copy(target, user, overwrite: true);
                    log?.Invoke("已同步游戏里改过的设置到 " + user);
                    break;
                }
            }

            foreach (var target in new[] { vic, rootCopy })
            {
                if (!File.Exists(target)) continue;
                File.Copy(user, target, overwrite: true);
            }
            log?.Invoke("启动参数已按本机硬件套用: " + HardwareDetect.Load(root)?.Describe());
            return vic;
        }
        catch (Exception ex)
        {
            log?.Invoke("套用启动参数失败: " + ex.Message);
            return null;
        }
    }
}
