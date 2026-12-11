using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class IconSupportTests
{
    private sealed class TestDrawingContext : DrawingContextAdapter
    {
        public List<Geometry> DrawnGeometries { get; } = new();
        public List<Brush?> DrawnBrushes { get; } = new();
        public List<Pen?> DrawnPens { get; } = new();
        public List<FormattedText> DrawnTexts { get; } = new();
        public List<ImageSource> DrawnImages { get; } = new();
        public List<Transform> PushedTransforms { get; } = new();

        public override void DrawLine(Pen pen, Point point0, Point point1) { }
        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle) { }
        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY) { }
        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY) { }

        public override void DrawText(FormattedText formattedText, Point origin)
        {
            DrawnTexts.Add(formattedText);
        }

        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry)
        {
            DrawnBrushes.Add(brush);
            DrawnPens.Add(pen);
            DrawnGeometries.Add(geometry);
        }

        public override void DrawImage(ImageSource imageSource, Rect rectangle)
        {
            DrawnImages.Add(imageSource);
        }

        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius) { }

        public override void PushTransform(Transform transform)
        {
            PushedTransforms.Add(transform);
        }

        public override void PushClip(Geometry clipGeometry) { }
        public override void PushOpacity(double opacity) { }
        public override void Pop() { }
        public override void Close() { }
    }

    [Fact]
    public void MenuFlyoutSubItem_IsSealed_AndUsesTemplateIconPresenter()
    {
        var geom = Geometry.Parse("M 0,0 L 8,8 Z");
        var subItem = new MenuFlyoutSubItem
        {
            Text = "Submenu",
            Icon = geom,
            Width = 180,
            Height = 32
        };

        var presenter = Layout(subItem, new Size(180, 32));

        Assert.True(typeof(MenuFlyoutSubItem).IsSealed);
        Assert.Same(geom, presenter.Icon);
        Assert.Null(presenter.VisualIcon);
    }

    [Fact]
    public void MenuFlyoutItem_RendersVectorGeometryIcon()
    {
        var geom = Geometry.Parse("M 0,0 L 10,10 L 0,10 Z");
        var item = new MenuFlyoutItem
        {
            Text = "Vector Item",
            Icon = geom,
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));
        var dc = Render(presenter);

        Assert.NotEmpty(dc.DrawnGeometries);
        Assert.Contains(geom, dc.DrawnGeometries);
    }

    [Fact]
    public void MenuFlyoutSubItem_RendersVectorGeometryIcon()
    {
        var geom = Geometry.Parse("M 2,2 L 12,12 L 2,12 Z");
        var subItem = new MenuFlyoutSubItem
        {
            Text = "Submenu with Vector",
            Icon = geom,
            Width = 180,
            Height = 32
        };

        var presenter = Layout(subItem, new Size(180, 32));
        var dc = Render(presenter);

        Assert.NotEmpty(dc.DrawnGeometries);
        Assert.Contains(geom, dc.DrawnGeometries);
    }

    [Fact]
    public void MenuFlyoutItem_ArrangesTemplateIconPresenter()
    {
        var geom = Geometry.Parse("M 0,0 L 5,5");
        var item = new MenuFlyoutItem
        {
            Text = "Template Icon Item",
            Icon = geom,
            Width = 160,
            Height = 32
        };

        var presenter = Layout(item, new Size(160, 32));

        Assert.Same(geom, presenter.Icon);
        Assert.Null(presenter.VisualIcon);
        Assert.True(presenter.RenderSize.Width > 0);
        Assert.True(presenter.RenderSize.Height > 0);
    }

    [Fact]
    public void MenuItem_RendersVectorGeometry_ThroughTemplateIconPresenter()
    {
        var geom = Geometry.Parse("M 0,0 L 8,8 Z");
        var item = new MenuItem
        {
            Header = "Menu Item",
            Icon = geom,
            Width = 120,
            Height = 30
        };

        var presenter = Layout(item, new Size(120, 30));
        var dc = Render(presenter);

        Assert.NotEmpty(dc.DrawnGeometries);
        Assert.Contains(geom, dc.DrawnGeometries);
    }

    [Fact]
    public void MenuFlyoutItem_RendersPathIcon()
    {
        var geom = Geometry.Parse("M 0,0 L 10,0 L 10,10 Z");
        var pathIcon = new PathIcon { Data = geom };
        var item = new MenuFlyoutItem
        {
            Text = "PathIcon Item",
            Icon = pathIcon,
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));
        Assert.Same(pathIcon, presenter.VisualIcon);

        var dc = Render(presenter);

        Assert.Contains(geom, dc.DrawnGeometries);
    }

    [Fact]
    public void MenuFlyoutItem_RendersSymbolEnum_AndSymbolIcon()
    {
        var item = new MenuFlyoutItem
        {
            Text = "Symbol Item",
            Icon = Symbol.Save,
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));
        var dc = Render(presenter);

        Assert.True(dc.DrawnTexts.Count > 0 || dc.DrawnGeometries.Count > 0);
    }

    [Fact]
    public void MenuFlyoutItem_RendersStringMarkup_AsGeometry()
    {
        var item = new MenuFlyoutItem
        {
            Text = "String Markup Item",
            Icon = "M 0,0 L 12,0 L 12,12 Z",
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));
        var dc = Render(presenter);

        Assert.NotEmpty(dc.DrawnGeometries);
    }

    [Fact]
    public void MenuFlyoutItem_RendersIconSource_PathIconSource()
    {
        var geom = Geometry.Parse("M 1,1 L 9,9");
        var iconSource = new PathIconSource { Data = geom };
        var item = new MenuFlyoutItem
        {
            Text = "IconSource Item",
            Icon = iconSource,
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));
        var realized = Assert.IsType<PathIcon>(presenter.VisualIcon);
        Assert.Same(geom, realized.Data);

        var dc = Render(presenter);

        Assert.Contains(geom, dc.DrawnGeometries);
    }

    [Fact]
    public void ToggleMenuFlyoutItem_SuppressesCustomIcon_WhenChecked()
    {
        var geom = Geometry.Parse("M 0,0 L 10,10");
        var item = new ToggleMenuFlyoutItem
        {
            Text = "Toggle Item",
            Icon = geom,
            IsChecked = true,
            Width = 150,
            Height = 32
        };

        var presenter = Layout(item, new Size(150, 32));

        Assert.Equal(Visibility.Collapsed, presenter.Visibility);

        item.IsChecked = false;
        item.Measure(new Size(150, 32));
        item.Arrange(new Rect(0, 0, 150, 32));

        Assert.Equal(Visibility.Visible, presenter.Visibility);
        var dcUnchecked = Render(presenter);
        Assert.Contains(geom, dcUnchecked.DrawnGeometries);
    }

    private static MenuIconPresenter Layout(MenuFlyoutItem item, Size size)
    {
        MenuFlyoutTemplateTestHelper.Apply(item);
        item.Measure(size);
        item.Arrange(new Rect(new Point(), size));
        return Assert.IsType<MenuIconPresenter>(item.FindName("PART_Icon"));
    }

    private static MenuIconPresenter Layout(MenuItem item, Size size)
    {
        LegacyMenuTemplateTestHelper.Apply(item);
        item.Measure(size);
        item.Arrange(new Rect(new Point(), size));
        return Assert.IsType<MenuIconPresenter>(item.FindName("PART_Icon"));
    }

    private static TestDrawingContext Render(MenuIconPresenter presenter)
    {
        var dc = new TestDrawingContext();
        presenter.Render(dc);
        return dc;
    }

    [Fact]
    public void IconElementConverter_ConvertsSymbolNames_AndTreatsOtherStringsAsGlyphs()
    {
        var converter = new IconElementConverter();
        Assert.True(converter.CanConvertFrom(typeof(string)));
        Assert.False(converter.CanConvertFrom(typeof(Geometry)));
        Assert.False(converter.CanConvertFrom(typeof(Symbol)));
        Assert.False(converter.CanConvertFrom(typeof(IconSource)));

        var glyph = Assert.IsType<FontIcon>(converter.ConvertFrom("M0,0 L10,10 Z"));
        Assert.Equal("M0,0 L10,10 Z", glyph.Glyph);

        var symbolResult = converter.ConvertFrom("Save");
        var symbolIcon = Assert.IsType<SymbolIcon>(symbolResult);
        Assert.Equal(Symbol.Save, symbolIcon.Symbol);

        var symbolPrefixed = converter.ConvertFrom("Symbol.Cut");
        var cutIcon = Assert.IsType<SymbolIcon>(symbolPrefixed);
        Assert.Equal(Symbol.Cut, cutIcon.Symbol);

        var geom = Geometry.Parse("M1,1 L2,2");
        Assert.Null(converter.ConvertFrom(geom));
        Assert.Null(converter.ConvertFrom(Symbol.Copy));
        Assert.Null(converter.ConvertFrom(new PathIconSource { Data = geom }));
    }

    [Fact]
    public void IconSourceElement_SynchronizesWithUnderlyingSource()
    {
        var geom1 = Geometry.Parse("M0,0 L5,5");
        var geom2 = Geometry.Parse("M0,0 L10,10");
        var pathSource = new PathIconSource { Data = geom1 };

        var element = new IconSourceElement { IconSource = pathSource };
        var child = Assert.IsType<PathIcon>(element.RealizedElement);
        Assert.Same(geom1, child.Data);

        // Update Data on source
        pathSource.Data = geom2;
        var child2 = Assert.IsType<PathIcon>(element.RealizedElement);
        Assert.Same(geom2, child2.Data);

        // Update Foreground on source
        var redBrush = new SolidColorBrush(Color.FromRgb(255, 0, 0));
        pathSource.Foreground = redBrush;
        var child3 = Assert.IsType<PathIcon>(element.RealizedElement);
        Assert.Same(redBrush, child3.Foreground);
    }

    [Fact]
    public void BitmapIcon_And_ImageIcon_PropertiesWorkCorrectly()
    {
        var uri = new Uri("https://example.com/icon.png");
        var bitmapIcon = new BitmapIcon
        {
            UriSource = uri,
            ShowAsMonochrome = false
        };
        Assert.Equal(uri, bitmapIcon.UriSource);
        Assert.False(bitmapIcon.ShowAsMonochrome);

        var imageIcon = new ImageIcon();
        Assert.Null(imageIcon.Source);
    }
}
