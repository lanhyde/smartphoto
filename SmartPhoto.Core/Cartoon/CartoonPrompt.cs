namespace SmartPhoto.Core.Cartoon;

/// <summary>
/// 提示词（docs/design/cartoon-generative.md 第 6 节）。要短：提到什么，模型就会画出什么——写「眼镜」，猫也戴上；风景里写「角色」，塔上冒出小人。
/// 所以只写风格和少数确定的事实。改这里的字就要重新看一遍对照图。
/// </summary>
public static class CartoonPrompt
{
    public static string For(CartoonStyle style, CartoonScene scene)
    {
        bool sketch = style == CartoonStyle.Sketch;
        var look = style switch
        {
            CartoonStyle.Anime => "a full-color Japanese anime movie still with clean line art",
            CartoonStyle.ThreeD => ThreeD(scene),
            CartoonStyle.Sketch => "a detailed black and white pencil sketch on white paper",
            _ => throw new ArgumentOutOfRangeException(nameof(style)),
        };
        return $"Change the style of this image to {look}. Keep everything else the same."
            + (scene.Dark && !sketch ? " It is night." : "")
            + (scene.BlackAndWhitePet ? " The animal is black and white." : "");
    }

    private static string ThreeD(CartoonScene scene)
    {
        // 人和猫狗都有时只说人：「characters」也包括猫狗
        var who = scene.HasPeople ? "stylized cartoon characters" : scene.HasPets ? "a stylized cartoon animal" : null;
        var light = scene.Dark ? null : "soft natural light";
        var with = string.Join(" and ", new[] { who, light }.Where(s => s is not null));
        return (scene.Dark ? "a 3D animated movie still" : "a bright 3D animated movie still") + (with.Length > 0 ? " with " + with : "");
    }
}
