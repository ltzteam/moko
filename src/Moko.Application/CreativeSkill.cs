using System.Reflection;

namespace Moko.Application;

public static class CreativeSkill
{
    public static string Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moko.Application.Skills.creative.md")
            ?? throw new InvalidOperationException("缺少内置创作 Skill");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
