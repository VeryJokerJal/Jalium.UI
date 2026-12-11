using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class FlowDocumentForegroundRenderingTests : IDisposable
{
    public FlowDocumentForegroundRenderingTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ViewerForegroundPaintsUnauthoredParagraphsAndFollowsContentAndColorChanges(int kind)
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var run = new Run("Initial document paragraph.");
        var paragraph = new Paragraph(run);
        var document = new FlowDocument(paragraph)
        {
            PageWidth = 320, PageHeight = 180, PagePadding = new Thickness(12), FontSize = 22
        };
        Control viewer = kind switch
        {
            0 => new FlowDocumentPageViewer { Document = document },
            1 => new FlowDocumentScrollViewer { Document = document },
            _ => new FlowDocumentReader { Document = document, ViewingMode = FlowDocumentReaderViewingMode.Scroll }
        };
        var colorOwner = viewer is FlowDocumentReader reader ? Assert.IsAssignableFrom<Control>(reader.ActiveViewer) : viewer;
        colorOwner.Foreground = Brushes.Blue;
        DocumentRenderingTestHelper.Layout(viewer);
        FlowDocumentPresentation Surface() => DocumentRenderingTestHelper.Descendants<FlowDocumentPresentation>(viewer).Single();
        TextBlock Body() => Assert.Single(Surface().Paragraphs);
        byte[] Paint() => DocumentRenderingTestHelper.Capture(context, Surface());
        Assert.Null(document.Foreground);
        Assert.Null(paragraph.Foreground);
        Assert.Same(Brushes.Blue, Body().Foreground);
        Assert.Same(DependencyProperty.UnsetValue, Body().ReadLocalValue(TextBlock.ForegroundProperty));
        var initial = Paint();
        Assert.True(HasColor(initial, blue: true), "The document body must paint; page chrome is not evidence of text.");

        run.Text = "Changed document paragraph with different glyphs.";
        DocumentRenderingTestHelper.Layout(viewer);
        var updated = Paint();
        Assert.True(HasColor(updated, blue: true));
        Assert.False(initial.AsSpan().SequenceEqual(updated));
        Assert.Same(paragraph, run.Parent);

        colorOwner.Foreground = Brushes.Red;
        DocumentRenderingTestHelper.Layout(viewer);
        Assert.Same(Brushes.Red, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: false));
        paragraph.Foreground = Brushes.Blue;
        DocumentRenderingTestHelper.Layout(viewer);
        Assert.Same(Brushes.Blue, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: true));
        paragraph.ClearValue(TextElement.ForegroundProperty);
        DocumentRenderingTestHelper.Layout(viewer);
        Assert.Same(Brushes.Red, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: false));
        Assert.Null(document.Foreground);

        document.Foreground = Brushes.Blue;
        DocumentRenderingTestHelper.Layout(viewer);
        Assert.Same(Brushes.Blue, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: true));
        document.ClearValue(TextElement.ForegroundProperty);
        DocumentRenderingTestHelper.Layout(viewer);
        Assert.Same(Brushes.Red, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: false));
    }

    [Fact]
    public void RichTextBoxDocumentInheritanceAndExplicitParagraphColorsRemainLive()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var paragraph = new Paragraph(new Run("Editor-owned document color."));
        var document = new FlowDocument(paragraph) { FontSize = 22 };
        // Non-native paragraph layout activates RichTextBox's shared document
        // presentation and its explicit SetDefaultForeground route.
        Css.SetStyle(paragraph, "margin:2px");
        var editor = new RichTextBox { Document = document, Foreground = Brushes.Red };
        DocumentRenderingTestHelper.Layout(editor);
        FlowDocumentPresentation Surface() => DocumentRenderingTestHelper.Descendants<FlowDocumentPresentation>(editor).Single();
        TextBlock Body() => Assert.Single(Surface().Paragraphs);
        byte[] Paint()
        {
            // RichTextBoxView prepares the owner document's paint-only state
            // during its real render. Inspect its private text ink afterwards.
            DocumentRenderingTestHelper.Capture(context, editor);
            return DocumentRenderingTestHelper.Capture(context, Surface());
        }
        Assert.Same(Brushes.Red, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: false));
        Assert.Same(DependencyProperty.UnsetValue, document.ReadLocalValue(TextElement.ForegroundProperty));
        Assert.Same(DependencyProperty.UnsetValue, paragraph.ReadLocalValue(TextElement.ForegroundProperty));
        Assert.Same(Brushes.Red, document.Foreground);
        Assert.Same(Brushes.Red, paragraph.Foreground);

        paragraph.Foreground = Brushes.Blue;
        DocumentRenderingTestHelper.Layout(editor);
        Assert.Same(Brushes.Blue, Body().Foreground);
        Assert.True(HasColor(Paint(), blue: true));
        paragraph.ClearValue(TextElement.ForegroundProperty);
        DocumentRenderingTestHelper.Layout(editor);
        Assert.Same(Brushes.Red, Body().Foreground);
        editor.Foreground = Brushes.Blue;
        DocumentRenderingTestHelper.Layout(editor);
        var recolored = Paint();
        Assert.Same(Brushes.Blue, Body().Foreground);
        Assert.True(HasColor(recolored, blue: true));
    }

    [Fact]
    public void ContentsProjectionClearsAnOldExplicitColorWhenItReturnsToInheritance()
    {
        var source = new Paragraph();
        var document = new FlowDocument(source);
        var proxy = new TextBlock();
        var owner = new Border { Child = proxy };
        owner.SetValue(TextElement.ForegroundProperty, Brushes.Blue);
        proxy.PresentDocumentContentsContext(source, document);
        Assert.Same(Brushes.Blue, proxy.Foreground);
        source.Foreground = Brushes.Red;
        proxy.PresentDocumentContentsContext(source, document);
        Assert.Same(Brushes.Red, proxy.Foreground);
        source.ClearValue(TextElement.ForegroundProperty);
        proxy.PresentDocumentContentsContext(source, document);
        Assert.Same(Brushes.Blue, proxy.Foreground);
        Assert.Same(DependencyProperty.UnsetValue, proxy.ReadLocalValue(TextBlock.ForegroundProperty));
        proxy.PresentDocumentContentsContext(source, document, Brushes.Red);
        Assert.Same(Brushes.Red, proxy.Foreground);
        GC.KeepAlive(owner);
    }

    [Fact]
    public void ReparentingAProjectionDetachesTheOldColorSourceAndRetainsLiveInk()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        using var presentation = new FlowDocumentPresentation();
        presentation.SetDocument(new FlowDocument(new Paragraph(new Run("Reparented document ink."))) { FontSize = 22 });
        var first = new Border();
        var second = new Border();
        first.SetValue(TextElement.ForegroundProperty, Brushes.Blue);
        second.SetValue(TextElement.ForegroundProperty, Brushes.Blue);
        first.Child = presentation;
        DocumentRenderingTestHelper.Layout(first);
        Assert.True(HasColor(DocumentRenderingTestHelper.Capture(context, presentation), blue: true));
        first.Child = null;
        second.Child = presentation;
        DocumentRenderingTestHelper.Layout(second);
        Assert.True(HasColor(DocumentRenderingTestHelper.Capture(context, presentation), blue: true));
        Assert.False(presentation.IsRenderDirty);
        Assert.False(Assert.Single(presentation.Paragraphs).IsRenderDirty);

        first.SetValue(TextElement.ForegroundProperty, Brushes.Red);
        Assert.False(presentation.IsRenderDirty);
        Assert.False(Assert.Single(presentation.Paragraphs).IsRenderDirty);
        second.SetValue(TextElement.ForegroundProperty, Brushes.Red);
        Assert.True(presentation.IsRenderDirty);
        Assert.True(HasColor(DocumentRenderingTestHelper.Capture(context, presentation), blue: false));
        second.Child = null;
        GC.KeepAlive(first);
        GC.KeepAlive(second);
    }

    private static bool HasColor(byte[] pixels, bool blue) => Enumerable.Range(0, pixels.Length / 4).Any(i =>
        pixels[i * 4 + (blue ? 0 : 2)] > 100 && pixels[i * 4 + (blue ? 2 : 0)] < 40 && pixels[i * 4 + 1] < 40);
}
