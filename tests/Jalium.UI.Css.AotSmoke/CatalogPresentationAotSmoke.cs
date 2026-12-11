using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Charts;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using static ControlAotSmoke;
using Coverage = CatalogControlInteractionAotSmoke.Coverage;

// All samples use typed data and actual default templates. Native comparisons
// below isolate content surfaces where a control also paints a frame or title;
// an opaque empty frame cannot satisfy the data-update assertion.
internal static class CatalogPresentationAotSmoke
{
    internal static bool TryRun(FrameworkElement element, FrameworkElement host, out Coverage coverage)
    {
        switch (element)
        {
            case ChartBase chart:
                coverage = Chart(chart, host);
                return true;
            case Sparkline spark:
                spark.Values = new double[] { 1, 4, 2, 5 };
                Layout(host);
                var sparkSurface = Part<SparklinePlotView>(spark, "PART_PlotView");
                Check(ReferenceEquals(sparkSurface.Owner, spark) && spark.HasData,
                    "Sparkline lost its populated plot owner");
                Changed(host, sparkSurface, () => spark.Values = new double[] { 1, 2, 4, 5 },
                    "Sparkline series replacement");
                coverage = Sample("populated sparkline, series update, native plot change");
                return true;
            case ChartLegend legend:
                var legendRow = new ChartLegendItem { Label = "Catalog revenue", Brush = Brushes.Red };
                var items = new ObservableCollection<ChartLegendItem> { legendRow };
                legend.Items = items;
                Changed(host, legend, () => legendRow.Label = "Updated revenue", "Legend item notification");
                Check(ContainsText(legend, "Updated revenue"), "Legend template did not update the data label");
                items.Add(new ChartLegendItem { Label = "Catalog costs", Brush = Brushes.Blue });
                Layout(host);
                Check(ContainsText(legend, "Catalog costs"), "Legend did not observe a collection addition");
                coverage = Sample("legend item and collection notifications with native text update");
                return true;
            case ChartTooltip tooltip:
                tooltip.SeriesTitle = "Catalog revenue";
                tooltip.XValue = "January";
                tooltip.YValue = "12";
                tooltip.SeriesBrush = Brushes.Red;
                Changed(host, tooltip, () => tooltip.YValue = "24", "Tooltip formatted value");
                Check(ContainsText(tooltip, "Y: 24"), "Tooltip value was not projected into its template");
                coverage = Sample("formatted chart values and native tooltip update");
                return true;
            case DocumentPageView page:
                coverage = PageView(page, host);
                return true;
            case DocumentViewer viewer:
                coverage = FixedDocument(viewer, host);
                return true;
            case FlowDocumentPageViewer viewer:
                coverage = FlowPage(viewer, host);
                return true;
            case FlowDocumentReader reader:
                coverage = FlowReader(reader, host);
                return true;
            case FlowDocumentScrollViewer viewer:
                coverage = FlowScroll(viewer, host);
                return true;
            case GeographicHeatmap heatmap:
                coverage = Geographic(heatmap, host);
                return true;
            case MapView map:
                coverage = Map(map, host);
                return true;
            case MapScaleBar scale:
                scale.Label = "100 km";
                scale.ScaleWidth = 100;
                Changed(host, scale, () => { scale.Label = "50 km"; scale.ScaleWidth = 70; },
                    "Map scale presentation");
                Check(ContainsText(scale, "50 km"), "Map scale label binding failed");
                coverage = Sample("scale distance/width update and native label/scale paint");
                return true;
            case MiniMap mini:
                coverage = Overview(mini, host);
                return true;
            case MarkdownBlockPresenter markdown:
                coverage = MarkdownBlock(markdown, host);
                return true;
            case DockItem item:
                coverage = DockTab(item, host);
                return true;
            case DockTabPanel tabs:
                coverage = DockTabs(tabs, host);
                return true;
            case DockLayout layout:
                coverage = DockLayoutContent(layout, host);
                return true;
            case DockIndicatorVisual indicator:
                indicator.ShowCenterCross = true;
                Changed(host, indicator, () => indicator.HoveredPosition = DockPosition.Center, "Dock target indicator");
                Layout(host);
                Check(Descendants<Jalium.UI.Shapes.Rectangle>(indicator)
                    .Any(rectangle => rectangle.Name == "IconFill" && rectangle.RenderSize.Width > 0),
                    "Dock target indicator did not present its target geometry");
                coverage = Sample("dock target geometry and hovered-target presentation change");
                return true;
            case Split:
                coverage = Splitter(host);
                return true;
            case SelectiveScrollingGrid panel:
                coverage = Children(panel, host);
                return true;
            case UniformGrid panel:
                panel.Rows = 2;
                panel.Columns = 2;
                coverage = Children(panel, host);
                return true;
            case VirtualizingStackPanel panel:
                coverage = Children(panel, host);
                return true;
            case Image image:
                image.Width = 120;
                image.Height = 80;
                image.HorizontalAlignment = HorizontalAlignment.Left;
                image.VerticalAlignment = VerticalAlignment.Top;
                image.Source = Picture(false);
                Changed(host, image, () => image.Source = Picture(true), "Image source replacement");
                Check(image.Source.Width > 0 && image.Source.Height > 0, "Image source has no intrinsic content size");
                coverage = Sample("vector image source, source replacement and native content update");
                return true;
            case SymbolIcon icon:
                icon.Width = 40;
                icon.Height = 40;
                icon.Symbol = Symbol.Cancel;
                Changed(host, icon, () => icon.Symbol = Symbol.Accept, "Symbol geometry selection");
                Check(icon.Geometry != null || !string.IsNullOrEmpty(icon.Glyph),
                    "Selected symbol has neither vector nor glyph content");
                coverage = Sample("symbol selection and native glyph/geometry update");
                return true;
            case ResizeGrip grip:
                grip.Width = 24;
                grip.Height = 24;
                grip.Foreground = Brushes.Red;
                Changed(host, grip, () => grip.Foreground = Brushes.Blue, "Resize grip foreground binding");
                Check(ReferenceEquals(Part<Jalium.UI.Shapes.Path>(grip, "PART_Grip").Stroke, Brushes.Blue),
                    "Resize grip template lost its owner foreground");
                coverage = Sample("actual resize-grip path and foreground binding update");
                return true;
            case TickBar ticks:
                ticks.Width = 300;
                ticks.Height = 16;
                ticks.Minimum = 0;
                ticks.Maximum = 100;
                ticks.TickFrequency = 20;
                ticks.Fill = Brushes.Black;
                Changed(host, ticks, () => ticks.TickFrequency = 10, "Tick frequency");
                coverage = Sample("numeric range, tick-frequency update and native tick geometry");
                return true;
            case Frame frame:
                coverage = Navigate(frame, host);
                return true;
            default:
                coverage = default;
                return false;
        }
    }

    private static Coverage Chart(ChartBase chart, FrameworkElement host)
    {
        chart.Width = 520;
        chart.Height = 320;
        chart.HorizontalAlignment = HorizontalAlignment.Left;
        chart.VerticalAlignment = VerticalAlignment.Top;
        chart.Title = "Catalog " + chart.GetType().Name;
        Action update;
        switch (chart)
        {
            case BarChart bar:
                var bars = new BarSeries { Title = "Revenue" };
                var barPoint = AddPoints(bars.DataPoints);
                bar.Series.Add(bars);
                update = () => barPoint.YValue = 18;
                break;
            case LineChart line:
                var lines = new LineSeries { Title = "Revenue" };
                var linePoint = AddPoints(lines.DataPoints);
                line.Series.Add(lines);
                update = () => linePoint.YValue = 18;
                break;
            case ScatterPlot scatter:
                var dots = new ScatterSeries { Title = "Samples" };
                dots.DataPoints.Add(new ChartDataPoint { XValue = 0.0, YValue = 10 });
                var scatterPoint = new ChartDataPoint { XValue = 1.0, YValue = 25 };
                dots.DataPoints.Add(scatterPoint);
                dots.DataPoints.Add(new ChartDataPoint { XValue = 2.0, YValue = 40 });
                scatter.Series.Add(dots);
                update = () => scatterPoint.YValue = 18;
                break;
            case CandlestickChart candle:
                var candlePoint = new OhlcDataPoint
                {
                    Date = new DateTime(2026, 1, 2), Open = 20, High = 45, Low = 10, Close = 30
                };
                candle.ItemsSource = new ObservableCollection<OhlcDataPoint>
                {
                    new() { Date = new DateTime(2026, 1, 1), Open = 15, High = 40, Low = 5, Close = 25 },
                    candlePoint,
                    new() { Date = new DateTime(2026, 1, 3), Open = 30, High = 50, Low = 15, Close = 35 }
                };
                update = () => candlePoint.Close = 15;
                break;
            case PieChart pie:
                var slice = new PieDataPoint { Label = "Revenue", Value = 30 };
                pie.Series.DataPoints.Add(slice);
                pie.Series.DataPoints.Add(new PieDataPoint { Label = "Costs", Value = 70 });
                update = () => slice.Value = 60;
                break;
            case GaugeChart gauge:
                gauge.Minimum = 0;
                gauge.Maximum = 100;
                gauge.Value = 25;
                update = () => gauge.Value = 75;
                break;
            case Heatmap heat:
                heat.Data = new double[,] { { 1, 2 }, { 3, 4 } };
                update = () => heat.Data = new double[,] { { 1, 3 }, { 2, 4 } };
                break;
            case GanttChart gantt:
                var task = new GanttTask
                {
                    Name = "Design", StartDate = new DateTime(2026, 1, 1),
                    EndDate = new DateTime(2026, 1, 5), Progress = 0.25
                };
                gantt.Tasks.Add(task);
                gantt.Tasks.Add(new GanttTask
                {
                    Name = "Build", StartDate = new DateTime(2026, 1, 3),
                    EndDate = new DateTime(2026, 1, 8), Progress = 0.1
                });
                update = () => task.Progress = 0.75;
                break;
            case FlowchartDiagram flow:
                var node = new FlowchartNode("start", "Start");
                flow.Nodes.Add(node);
                flow.Nodes.Add(new FlowchartNode("done", "Done"));
                flow.Edges.Add(new FlowchartEdge("start", "done", "Next"));
                update = () => node.Label = "Updated start";
                break;
            case NetworkGraph network:
                network.LayoutAlgorithm = NetworkLayoutAlgorithm.Circular;
                var networkNode = new NetworkNode { Id = "a", Label = "Node A" };
                network.Nodes.Add(networkNode);
                network.Nodes.Add(new NetworkNode { Id = "b", Label = "Node B" });
                network.Nodes.Add(new NetworkNode { Id = "c", Label = "Node C" });
                network.Links.Add(new NetworkLink { SourceId = "a", TargetId = "b" });
                network.Links.Add(new NetworkLink { SourceId = "b", TargetId = "c" });
                update = () => networkNode.Label = "Updated A";
                break;
            case SankeyDiagram sankey:
                sankey.Nodes.Add(new SankeyNode { Id = "a", Label = "Supply A" });
                sankey.Nodes.Add(new SankeyNode { Id = "b", Label = "Supply B" });
                sankey.Nodes.Add(new SankeyNode { Id = "c", Label = "Demand" });
                var link = new SankeyLink { SourceId = "a", TargetId = "c", Value = 3 };
                sankey.Links.Add(link);
                sankey.Links.Add(new SankeyLink { SourceId = "b", TargetId = "c", Value = 7 });
                update = () => link.Value = 6;
                break;
            case TreeMap tree:
                var area = new TreeMapItem { Label = "First", Value = 2 };
                tree.Items.Add(area);
                tree.Items.Add(new TreeMapItem { Label = "Second", Value = 4 });
                update = () => area.Value = 7;
                break;
            default:
                throw new InvalidOperationException("Add typed chart data for " + chart.GetType().Name);
        }

        Layout(host);
        var plot = Part<ChartPlotView>(chart, "PART_PlotView");
        Check(ReferenceEquals(plot.Owner, chart), "Chart plot did not retain its real owner");
        // Capture only the plot, excluding the title, legend, and frame.
        Changed(host, plot, update, chart.GetType().Name + " data notification");
        return Sample("typed chart data, model update, native plot ink and changed data pixels");
    }

    private static ChartDataPoint AddPoints(ICollection<ChartDataPoint> points)
    {
        points.Add(new ChartDataPoint { XValue = "A", YValue = 10 });
        var middle = new ChartDataPoint { XValue = "B", YValue = 25 };
        points.Add(middle);
        points.Add(new ChartDataPoint { XValue = "C", YValue = 40 });
        return middle;
    }

    private static Coverage PageView(DocumentPageView page, FrameworkElement host)
    {
        var paginator = new CatalogPaginator();
        page.DocumentPaginator = paginator;
        page.PageNumber = 0;
        Changed(host, page, () => page.PageNumber = 1, "Document page navigation");
        Check(page.DocumentPage.Visual is TextBlock { Text: "Catalog fixed page 2" },
            "DocumentPageView did not connect the requested page visual");
        return Sample("three-page paginator, page change and native document text update", true);
    }

    private static Coverage FixedDocument(DocumentViewer viewer, FrameworkElement host)
    {
        viewer.Document = new CatalogPaginator();
        Layout(host);
        Check(viewer.PageCount == 3 && viewer.CurrentPage == 1, "DocumentViewer did not read the paginator");
        Changed(host, viewer, viewer.NextPage, "DocumentViewer NextPage");
        Check(viewer.CurrentPage == 2, "DocumentViewer did not navigate to page 2");
        viewer.PreviousPage();
        Check(viewer.CurrentPage == 1, "DocumentViewer did not navigate back to page 1");
        return Sample("real page visuals, next/previous commands and native page change", true);
    }

    private static FlowDocument FlowContent(out Run first)
    {
        first = new Run("Catalog initial document paragraph.");
        var document = new FlowDocument(new Paragraph(first))
        {
            PageWidth = 320, PageHeight = 150, PagePadding = new Thickness(12), FontSize = 16
        };
        for (int i = 0; i < 12; i++)
            document.Blocks.Add(new Paragraph(new Run($"Catalog paragraph {i + 2}: text for pagination and selection.")));
        return document;
    }

    private static Coverage FlowPage(FlowDocumentPageViewer viewer, FrameworkElement host)
    {
        viewer.Document = FlowContent(out var first);
        Layout(host);
        Check(viewer.PageCount > 1 && viewer.PageViews.Count > 0, "Flow page viewer did not paginate real content");
        viewer.NextPage();
        Check(viewer.PageNumber == 2, "Flow page viewer NextPage failed");
        viewer.FirstPage();
        Changed(host, viewer, () => first.Text = "Catalog amended document paragraph.", "Flow page document mutation");
        Check(viewer.Find("amended") && viewer.Selection?.Text == "amended", "Flow page viewer search did not select text");
        return Sample("flow pagination, page navigation, text mutation, search selection and native page update", true);
    }

    private static Coverage FlowReader(FlowDocumentReader reader, FrameworkElement host)
    {
        reader.Document = FlowContent(out var first);
        Layout(host);
        Check(reader.PageCount > 1, "Flow reader did not paginate real content");
        reader.NextPage();
        Check(reader.PageNumber == 2, "Flow reader navigation failed");
        reader.FirstPage();
        reader.ViewingMode = FlowDocumentReaderViewingMode.Scroll;
        Check(reader.ActiveViewer is FlowDocumentScrollViewer && reader.IsScrollMode,
            "Flow reader did not activate continuous document presentation");
        Changed(host, reader, () => first.Text = "Catalog amended document paragraph.", "Flow reader document mutation");
        Check(reader.Find("amended") && reader.Selection?.Text == "amended", "Flow reader search selection failed");
        return Sample("flow modes, page navigation, document mutation and native continuous text update", true);
    }

    private static Coverage FlowScroll(FlowDocumentScrollViewer viewer, FrameworkElement host)
    {
        viewer.Document = FlowContent(out var first);
        Changed(host, viewer, () => first.Text = "Catalog amended document paragraph.", "Flow scroll document mutation");
        Check(viewer.Find("amended") && viewer.Selection?.Text == "amended", "Flow scroll search did not select document text");
        Check(!viewer.Find("missing catalog phrase"), "Flow scroll search returned a nonexistent phrase");
        return Sample("continuous document, text mutation, search selection and native content update", true);
    }

    private static Coverage Geographic(GeographicHeatmap map, FrameworkElement host)
    {
        map.Width = 420;
        map.Height = 260;
        map.Bounds = new Rect(-10, -10, 20, 20);
        map.Points = new HeatPointCollection { new(0, 0), new(3, 3, 0.5) };
        Layout(host);
        var surface = Part<GeographicHeatmapView>(map, "PART_HeatmapView");
        Changed(host, surface, () => map.Points.Add(new HeatPoint(-4, -4)), "Geographic heat-point collection");
        return Sample("geographic points, collection addition and native heatmap image update");
    }

    private static MapMarker PopulateMap(MapView map)
    {
        // Keep the URL empty so this fixture never contacts an external tile
        // service. Local geographic overlays and zoom remain observable.
        map.TileSource = new MapTileSource { Attribution = "Catalog local overlays" };
        map.Center = new GeoPoint(0, 0);
        map.ZoomLevel = 4;
        var marker = new MapMarker { Location = new GeoPoint(0, 0), Label = "Catalog marker", Fill = Brushes.Red };
        map.Markers = new MapMarkerCollection { marker };
        return marker;
    }

    private static Coverage Map(MapView map, FrameworkElement host)
    {
        map.Width = 420;
        map.Height = 260;
        var marker = PopulateMap(map);
        Layout(host);
        var surface = Part<MapViewSurface>(map, "PART_MapSurface");
        Changed(host, surface, () => marker.Location = new GeoPoint(2, 3), "Geographic marker location");
        double zoom = map.ZoomLevel;
        Part<Button>(map, "PART_ZoomInButton").PerformClick();
        Check(map.ZoomLevel == zoom + 1, "Map template zoom command did not reach its owner");
        Layout(host);
        var roundTrip = map.ScreenToGeo(map.GeoToScreen(marker.Location));
        Check(Math.Abs(roundTrip.Latitude - marker.Location.Latitude) < 0.00001 &&
            Math.Abs(roundTrip.Longitude - marker.Location.Longitude) < 0.00001,
            "Map coordinate conversion lost the marker location");
        return Sample("offline geographic marker, location notification, zoom command and native overlay update", true);
    }

    private static Coverage Overview(MiniMap mini, FrameworkElement host)
    {
        var target = new StackPanel();
        target.Children.Add(new TextBlock { Text = "Catalog overview document", Height = 60 });
        target.Children.Add(new TextBlock { Text = "Second document section", Height = 100 });
        Layout(target);
        mini.Target = target;
        mini.AutoScale = false;
        mini.Width = 240;
        mini.Height = 160;
        mini.ContentRenderMode = MiniMapRenderMode.Outline;
        mini.HighlightMarkers = new ObservableCollection<MiniMapMarker>
        {
            new() { X = 0.2, Y = 0.3, Color = Brushes.Red, Size = 12 }
        };
        Layout(host);
        var surface = Part<MiniMapSurface>(mini, "PART_OverviewSurface");
        Changed(host, surface, () => mini.HighlightMarkers.Add(
            new MiniMapMarker { X = 0.7, Y = 0.6, Color = Brushes.Blue, Size = 14 }), "MiniMap marker collection");
        Check(ReferenceEquals(surface.Owner, mini) && ReferenceEquals(mini.Target, target),
            "MiniMap overview lost its document or owner");
        return Sample("real document outline, highlight markers and native overview update");
    }

    private static Coverage MarkdownBlock(MarkdownBlockPresenter presenter, FrameworkElement host)
    {
        switch (presenter)
        {
            case MarkdownCodePresenter code:
                code.Code = "int value = 1;";
                code.CodeLanguage = "csharp";
                Changed(host, code, () => code.Code = "int value = 42;", "Markdown code content");
                Check(Part<MarkdownCodeTextPresenter>(code, "PART_CodeText").Code == code.Code,
                    "Markdown code template lost its code binding");
                return Sample("syntax-highlighted code, template binding and native code update");
            case MarkdownImagePresenter image:
                image.Source = Picture(false);
                image.Alt = "Catalog diagram";
                image.Caption = "Catalog image";
                Layout(host);
                var contentImage = Descendants<Image>(image).Single();
                Changed(host, contentImage, () => image.Source = Picture(true), "Markdown image source");
                Check(ReferenceEquals(contentImage.Source, image.Source) && image.HasSource,
                    "Markdown image template did not retain its source");
                return Sample("actual image source, caption and native image update");
            case MarkdownRulePresenter rule:
                rule.Width = 200;
                rule.HorizontalAlignment = HorizontalAlignment.Left;
                Changed(host, rule, () => rule.Width = 360, "Markdown rule extent");
                return Sample("themed rule geometry and native extent update");
            case MarkdownDiagramPresenter diagram:
                var mermaid = new MermaidDiagram { Source = "flowchart LR\n  A[Start] --> B[Done]" };
                diagram.Content = mermaid;
                Changed(host, diagram, () => mermaid.Source = "flowchart LR\n  A[Updated start] --> B[Done]",
                    "Markdown diagram data");
                Check(mermaid.Content is FlowchartDiagram flow && flow.Nodes.Count == 2 && flow.Edges.Count == 1,
                    "Markdown diagram did not produce its typed graph content");
                return Sample("parsed diagram nodes/edge and native graph update");
            case MarkdownListPresenter list:
                list.IsOrdered = true;
                list.StartIndex = 1;
                var rows = new StackPanel();
                var firstText = new TextBlock { Text = "First catalog item" };
                var firstItem = new MarkdownListItemPresenter
                {
                    MarkerKind = MarkdownListMarkerKind.Number, ItemNumber = 1, Content = firstText
                };
                rows.Children.Add(firstItem);
                rows.Children.Add(new MarkdownListItemPresenter
                {
                    MarkerKind = MarkdownListMarkerKind.Number, ItemNumber = 2,
                    Content = new TextBlock { Text = "Second catalog item" }
                });
                list.Content = rows;
                Changed(host, list, () => firstText.Text = "Updated catalog item", "Markdown list text");
                Check(ContainsText(list, "Updated catalog item") && firstItem.Marker.Contains('1'),
                    "Markdown list did not present its item text and ordinal marker");
                return Sample("ordered list content, item markers and native text update");
            case MarkdownTablePresenter table:
                table.ColumnCount = 2;
                table.RowCount = 2;
                var cells = new Grid();
                cells.ColumnDefinitions.Add(new ColumnDefinition());
                cells.ColumnDefinitions.Add(new ColumnDefinition());
                cells.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                cells.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                TextBlock? value = null;
                for (int row = 0; row < 2; row++)
                    for (int column = 0; column < 2; column++)
                    {
                        var text = new TextBlock { Text = row == 0 ? $"Column {column + 1}" : $"Value {column + 1}" };
                        var cell = new MarkdownTableCellPresenter
                        {
                            RowIndex = row, ColumnIndex = column, IsHeaderCell = row == 0, Content = text
                        };
                        Grid.SetRow(cell, row);
                        Grid.SetColumn(cell, column);
                        cells.Children.Add(cell);
                        if (row == 1 && column == 1) value = text;
                    }
                table.Content = cells;
                Changed(host, table, () => value!.Text = "Updated value", "Markdown table cell");
                Check(ContainsText(table, "Updated value"), "Markdown table content was not presented");
                return Sample("two-column table, header/data cells and native cell update");
            default:
                var body = new TextBlock { Text = "Catalog block content" };
                presenter.Content = body;
                if (presenter is MarkdownHeadingPresenter heading) heading.Level = 1;
                if (presenter is MarkdownListItemPresenter listItem)
                {
                    listItem.MarkerKind = MarkdownListMarkerKind.Task;
                    listItem.IsChecked = true;
                }
                if (presenter is MarkdownFootnotePresenter footnote) footnote.Number = 2;
                if (presenter is MarkdownTableCellPresenter tableCell) tableCell.IsHeaderCell = true;
                Changed(host, presenter, () => body.Text = "Updated catalog block", "Markdown block child content");
                Check(ContainsText(presenter, "Updated catalog block") && Descendants<TextBlock>(presenter).Contains(body),
                    "Markdown template did not retain its real child content");
                return Sample("typed block child content, template projection and native text update");
        }
    }

    private static Coverage DockTab(DockItem item, FrameworkElement host)
    {
        var tabs = new DockTabPanel();
        item.Header = "Catalog first document";
        item.Content = new TextBlock { Text = "First catalog document" };
        tabs.Items.Add(item);
        Rehost(host, tabs);
        var second = new DockItem { Header = "Second", Content = new TextBlock { Text = "Second catalog document" } };
        tabs.Items.Add(second);
        Changed(host, tabs, () => tabs.SelectedIndex = 1, "Dock selected document");
        Check(second.IsSelected && !item.IsSelected && ContainsText(tabs, "Second catalog document"),
            "Dock panel did not present the selected document");
        tabs.SelectedIndex = 0;
        Layout(host);
        Check(item.IsSelected && ContainsText(tabs, "First catalog document"), "Dock item selection did not restore its content");
        return Sample("original dock item in real owner, selection and native document update", true);
    }

    private static Coverage DockTabs(DockTabPanel tabs, FrameworkElement host)
    {
        tabs.Items.Add(new DockItem { Header = "First", Content = new TextBlock { Text = "First catalog document" } });
        var second = new DockItem { Header = "Second", Content = new TextBlock { Text = "Second catalog document" } };
        tabs.Items.Add(second);
        Changed(host, tabs, () => tabs.SelectedIndex = 1, "Dock selected document");
        Check(second.IsSelected && ContainsText(tabs, "Second catalog document"), "Dock selection did not present content");
        Check(second.TryClose() && tabs.Items.Count == 1, "Dock close did not remove its document");
        Layout(host);
        return Sample("two documents, selection, close and native selected-content update", true);
    }

    private static Coverage DockLayoutContent(DockLayout layout, FrameworkElement host)
    {
        var body = new TextBlock { Text = "Catalog docked document" };
        var tabs = new DockTabPanel();
        tabs.Items.Add(new DockItem { Header = "Document", Content = body });
        layout.Content = tabs;
        Changed(host, layout, () => body.Text = "Updated docked document", "DockLayout child document");
        Check(ReferenceEquals(Part<ContentPresenter>(layout, "PART_Content").Content, tabs) &&
            ContainsText(layout, "Updated docked document"), "DockLayout lost its real document host");
        return Sample("dock owner hierarchy, retained document identity and native content update");
    }

    private static Coverage Children(Panel panel, FrameworkElement host)
    {
        var first = new TextBlock { Text = "First catalog child", Height = 40 };
        var second = new TextBlock { Text = "Second catalog child", Height = 40 };
        if (panel is Grid grid)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(second, 1);
        }
        panel.Children.Add(first);
        panel.Children.Add(second);
        Changed(host, panel, () => second.Text = "Updated catalog child", "Panel child content");
        Check(ReferenceEquals(first.VisualParent, panel) && ReferenceEquals(second.VisualParent, panel) &&
            first.RenderSize.Width > 0 && second.RenderSize.Height > 0,
            "Layout panel did not measure and arrange its actual children");
        return Sample("two real children, layout ownership, text update and native content pixels");
    }

    private static Coverage Splitter(FrameworkElement host)
    {
        var owner = new DockSplitPanel { Orientation = Orientation.Horizontal, Height = 200 };
        var first = new TextBlock { Text = "First split document" };
        var second = new TextBlock { Text = "Second split document" };
        owner.Children.Add(first);
        owner.Children.Add(second);
        Rehost(host, owner);
        Layout(host);
        // Split is created and indexed by DockSplitPanel. Exercise that actual
        // generated instance rather than fabricating its internal ownership.
        var splitter = Descendants<Split>(owner).Single();
        double before = first.RenderSize.Width;
        var position = splitter.TranslatePoint(new Point(2, 20), owner);
        Changed(host, owner, () =>
        {
            splitter.RaiseEvent(MouseButton(UIElement.MouseDownEvent, position, MouseButtonState.Pressed));
            Check(splitter.IsDragging, "Generated dock splitter did not enter its drag state");
            splitter.RaiseEvent(new MouseEventArgs(UIElement.MouseMoveEvent, new Point(position.X + 40, position.Y),
                MouseButtonState.Pressed, MouseButtonState.Released, MouseButtonState.Released,
                MouseButtonState.Released, MouseButtonState.Released, ModifierKeys.None, 1));
            splitter.RaiseEvent(MouseButton(UIElement.MouseUpEvent, new Point(position.X + 40, position.Y),
                MouseButtonState.Released));
        }, "Generated Split pane resize");
        Check(!splitter.IsDragging && first.RenderSize.Width > before + 20 &&
            second.RenderSize.Width > 0, "Dock splitter did not resize and release its two real panes");
        return Sample("generated Split in real DockSplitPanel, pointer drag and native pane-layout update", true);
    }

    private static MouseButtonEventArgs MouseButton(RoutedEvent routedEvent, Point point, MouseButtonState state) =>
        new(routedEvent, point, Jalium.UI.Input.MouseButton.Left, state, 1, state,
            MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, ModifierKeys.None, 0);

    private static Coverage Navigate(Frame frame, FrameworkElement host)
    {
        var first = new Page { Content = new TextBlock { Text = "First catalog page" } };
        var second = new Page { Content = new TextBlock { Text = "Second catalog page" } };
        Check(frame.Navigate(first), "Frame did not accept a typed first Page");
        Changed(host, frame, () => Check(frame.Navigate(second), "Frame did not accept a typed second Page"),
            "Frame object navigation");
        Check(ReferenceEquals(frame.Content, second) && ContainsText(frame, "Second catalog page"),
            "Frame did not present its current page");
        frame.GoBack();
        Layout(host);
        Check(ReferenceEquals(frame.Content, first), "Frame journal did not restore the previous typed page");
        return Sample("typed page navigation, journal back and native page-content update", true);
    }

    private static DrawingImage Picture(bool alternate) => new(new GeometryDrawing(
        alternate ? Brushes.Blue : Brushes.Red, null,
        alternate ? new RectangleGeometry(new Rect(0, 0, 48, 32))
            : new EllipseGeometry(new Point(24, 16), 24, 16)));

    private static void Changed(FrameworkElement host, FrameworkElement surface, Action update, string operation)
    {
        Layout(host);
        var context = RenderContext.Current ?? throw new InvalidOperationException("Native catalog render context is absent");
        var before = NativeControlRenderingSmoke.Capture(surface, context);
        Check(NativeControlRenderingSmoke.HasInk(before), operation + ": initial populated surface has no native ink");
        update();
        Layout(host);
        var after = NativeControlRenderingSmoke.Capture(surface, context);
        Check(NativeControlRenderingSmoke.HasInk(after), operation + ": updated surface has no native ink");
        Check(!before.AsSpan().SequenceEqual(after), operation + ": data update did not change native content pixels");
    }

    private static void Rehost(FrameworkElement host, FrameworkElement owner)
    {
        var border = host as Border ?? throw new InvalidOperationException("Catalog presentation expects its Border host");
        border.Child = null;
        border.Child = owner;
    }

    private static T Part<T>(Control control, string name) where T : class =>
        control.FindName(name) as T ?? throw new InvalidOperationException($"Missing {typeof(T).Name} {name}");

    private static bool ContainsText(DependencyObject root, string text) =>
        Descendants<TextBlock>(root).Any(block => block.Text.Contains(text, StringComparison.Ordinal));

    private static Coverage Sample(string description, bool action = false) => new(true, action, true, description);

    private sealed class CatalogPaginator : DocumentPaginator, IDocumentPaginatorSource
    {
        public override bool IsPageCountValid => true;
        public override int PageCount => 3;
        public override Size PageSize { get; set; } = new(320, 180);
        public override IDocumentPaginatorSource Source => this;
        DocumentPaginator IDocumentPaginatorSource.DocumentPaginator => this;

        public override DocumentPage GetPage(int pageNumber)
        {
            if (pageNumber < 0 || pageNumber >= PageCount) return DocumentPage.Missing;
            var text = new TextBlock
            {
                Text = $"Catalog fixed page {pageNumber + 1}", FontSize = 24,
                Foreground = Brushes.Black, Padding = new Thickness(12)
            };
            // A paginator supplies a laid-out page visual in page coordinates.
            text.Measure(PageSize);
            text.Arrange(new Rect(PageSize));
            return new DocumentPage(text, PageSize, new Rect(PageSize), new Rect(PageSize));
        }
    }
}
