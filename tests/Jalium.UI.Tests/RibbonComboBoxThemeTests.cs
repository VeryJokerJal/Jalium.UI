using Jalium.UI.Controls;
using Jalium.UI.Controls.Ribbon;
using Jalium.UI.Data;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class RibbonComboBoxThemeTests
{
    public RibbonComboBoxThemeTests() => ScrollBarTemplateTestHelper.Register();

    [Fact]
    public void DefaultStyleUsesTheComboSpecificTextProjection()
    {
        var combo = new RibbonComboBox { Text = "Initial choice" };
        Layout(combo);

        Assert.Equal(typeof(RibbonComboBox), combo.DefaultStyleKey);
        Assert.Equal("Initial choice", combo.Label);
        Assert.Equal("Initial choice", Caption(combo).Text);
        Assert.True(Caption(combo).ActualWidth > 0);
        Assert.True(Caption(combo).ActualHeight > 0);
    }

    [Fact]
    public void InitialAndUpdatedGallerySelectionReachTheRealHeader()
    {
        var gallery = new RibbonGallery();
        gallery.Items.Add("First choice");
        gallery.Items.Add("Second choice");
        gallery.SelectedItem = "First choice";
        var combo = new RibbonComboBox();
        combo.Items.Add(gallery);
        Layout(combo);

        Assert.Equal("First choice", combo.SelectionBoxItem);
        Assert.Equal("First choice", combo.Text);
        Assert.Equal("First choice", Caption(combo).Text);

        gallery.SelectedItem = "Second choice";
        Layout(combo);

        Assert.Equal("Second choice", combo.SelectionBoxItem);
        Assert.Equal("Second choice", combo.Text);
        Assert.Equal("Second choice", combo.Label);
        Assert.Equal("Second choice", Caption(combo).Text);
    }

    [Fact]
    public void ClearingSelectionClearsTheExistingHeaderCaption()
    {
        var gallery = new RibbonGallery();
        gallery.Items.Add("Selected choice");
        var combo = new RibbonComboBox();
        combo.Items.Add(gallery);
        gallery.SelectedItem = "Selected choice";
        Layout(combo);
        var caption = Caption(combo);
        Assert.Equal("Selected choice", caption.Text);

        gallery.SelectedItem = null;
        Layout(combo);

        Assert.Equal(string.Empty, combo.SelectionBoxItem);
        Assert.Equal(string.Empty, combo.Text);
        Assert.Equal(string.Empty, combo.Label);
        Assert.Same(caption, Caption(combo));
        Assert.Equal(string.Empty, caption.Text);
    }

    [Fact]
    public void TextEditsKeepTheExternalBindingAndDefaultCaptionBinding()
    {
        var source = new TextBlock { Text = "Bound choice" };
        var combo = new RibbonComboBox { IsEditable = true };
        combo.SetBinding(RibbonComboBox.TextProperty, new Binding(nameof(TextBlock.Text))
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        Layout(combo);
        Assert.Equal("Bound choice", Caption(combo).Text);

        combo.SetCurrentValue(RibbonComboBox.TextProperty, "Edited choice");
        Layout(combo);

        Assert.Equal("Edited choice", source.Text);
        Assert.Equal("Edited choice", combo.Label);
        Assert.Equal("Edited choice", Caption(combo).Text);
        Assert.NotNull(BindingOperations.GetBindingExpression(combo, RibbonComboBox.TextProperty));

        source.Text = "Source update";
        Layout(combo);
        Assert.Equal("Source update", combo.Text);
        Assert.Equal("Source update", Caption(combo).Text);
    }

    private static TextBlock Caption(RibbonComboBox combo)
    {
        var button = Descendants<Button>(combo).Single(child => child.Name == "PART_HeaderButton");
        return Assert.Single(Descendants<TextBlock>(button).Where(text => text.Text != "⌄"));
    }

    private static IEnumerable<T> Descendants<T>(Visual root) where T : Visual
    {
        for (int index = 0; index < root.VisualChildrenCount; index++)
        {
            var child = root.GetVisualChild(index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(320, 100));
        element.Arrange(new Rect(0, 0, 320, 100));
        element.UpdateLayout();
    }
}
