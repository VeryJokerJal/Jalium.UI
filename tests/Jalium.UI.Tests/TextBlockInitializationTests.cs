using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Jalium.UI.Controls;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

public sealed class TextBlockInitializationTests
{
    [Fact]
    public void TextBlockCannotBeInitializedBeforeTheBrushGuardOnAndroidAot()
    {
        // JIT runs can pass in both orders even when Mono AOT hoists field initialization.
        Assert.False(typeof(TextBlock).Attributes.HasFlag(TypeAttributes.BeforeFieldInit));
    }

    [Theory]
    [InlineData(typeof(Control))]
    [InlineData(typeof(TextBlock))]
    [InlineData(typeof(SolidColorBrush))]
    public void FirstTypeUsedDoesNotBreakSharedTextProperties(Type first)
    {
        // Use a fresh copy so previous tests cannot preinitialize the controls.
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Control).Assembly.Location);
            Type Resolve(Type type) => assembly.GetType(type.FullName!, throwOnError: true)!;
            RuntimeHelpers.RunClassConstructor(Resolve(first).TypeHandle);
            var control = Resolve(typeof(Control));
            var text = Resolve(typeof(TextBlock));
            foreach (var field in new[] { nameof(Control.FontStretchProperty), nameof(Control.ForegroundProperty) })
            {
                var property = control.GetField(field)!.GetValue(null);
                Assert.NotNull(property);
                Assert.Same(property, text.GetField(field)!.GetValue(null));
            }
        }
        finally
        {
            context.Unload();
        }
    }
}
