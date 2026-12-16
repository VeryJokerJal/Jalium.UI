namespace Jalium.UI.Markup;

/// <summary>Path-only dependency helpers shared by the compiled and lightweight evaluators.</summary>
internal static class RazorDependencyPath
{
    internal static string GetRootIdentifier(string path)
    {
        var dotIndex = path.IndexOf('.');
        var bracketIndex = path.IndexOf('[');
        if (dotIndex < 0)
            return bracketIndex < 0 ? path : path[..bracketIndex];
        if (bracketIndex < 0)
            return path[..dotIndex];
        return path[..Math.Min(dotIndex, bracketIndex)];
    }
}
