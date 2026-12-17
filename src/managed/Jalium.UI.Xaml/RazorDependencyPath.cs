namespace Jalium.UI.Markup;

/// <summary>Path-only dependency helpers shared by the compiled and lightweight evaluators.</summary>
internal static class RazorDependencyPath
{
    // Restrict this shortcut to unambiguous property names. Starting each
    // segment with A-Z excludes C# keywords. Leave escaped identifiers,
    // indexers, method calls and other expression syntax to the full analyzer.
    internal static bool IsSimplePropertyPath(ReadOnlySpan<char> path)
    {
        if (path is ['#' or '$', '.', ..])
            path = path[2..];

        bool startsSegment = true;
        foreach (char c in path)
        {
            if (startsSegment ? !char.IsAsciiLetterUpper(c) : c != '.' && !char.IsAsciiLetterOrDigit(c))
                return false;
            startsSegment = c == '.';
        }

        return !startsSegment;
    }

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
