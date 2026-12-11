using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.DevTools;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Data;
using Jalium.UI.Diagnostics;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using ShapePath = Jalium.UI.Shapes.Path;
using static ControlAotSmoke;

// Diagnostic controls receive the same typed models and commands as their real
// host. No reflected test accessors or broad metadata roots are introduced here.
internal static class CatalogDevToolsAotSmoke
{
    internal static bool TryRun(FrameworkElement element, FrameworkElement host,
        out CatalogControlInteractionAotSmoke.Coverage coverage)
    {
        bool action = false;
        string description;
        switch (element)
        {
            case DevToolsActionButton button:
                button.Label = "Catalog diagnostic action";
                button.IsToggle = true;
                int clicks = 0;
                button.Command = new RelayCommand(() => clicks++);
                Layout(host);
                button.PerformClick();
                Check(button.IsActive && clicks == 1, "Diagnostic toggle did not invoke its command exactly once");
                button.PerformClick();
                Check(!button.IsActive && clicks == 2, "Diagnostic toggle did not return to inactive");
                Text(button, button.Label);
                action = true; description = "diagnostic caption, toggle and command";
                break;
            case DevToolsReadout readout:
                readout.Label = "Frame time";
                BindText(readout, DevToolsReadout.ValueTextProperty, host, "12 ms");
                description = "live value binding and readout text";
                break;
            case DevToolsMeterRow meter:
                meter.Label = "Glyph cache"; meter.Fraction = .5;
                BindText(meter, DevToolsMeterRow.ValueTextProperty, host, "32 / 64");
                meter.Fraction = .75; Layout(host);
                Check(Descendants<ProgressBar>(meter).Any(p => Math.Abs(p.Value - .75) < .001),
                    "Diagnostic meter did not project its updated fraction");
                description = "meter value text binding and live fractional range";
                break;
            case DevToolsTag tag:
                tag.Text = "ready"; Layout(host); Text(tag, tag.Text);
                tag.Text = "updated"; Layout(host); Text(tag, tag.Text);
                description = "semantic tag text and source update";
                break;
            case DevToolsHeading heading:
                heading.Text = "Catalog details"; Layout(host); Text(heading, heading.DisplayText);
                heading.Text = "Updated details"; Layout(host); Text(heading, heading.DisplayText);
                description = "diagnostic heading and formatted source update";
                break;
            case DevToolsDetailRow detail:
                detail.Label = "Opacity"; detail.ValueKind = DevToolsResourceValueKind.Number;
                BindText(detail, DevToolsDetailRow.ValueTextProperty, host, "0.75");
                description = "typed diagnostic value and live text binding";
                break;
            case DevToolsDetailSection section:
                var item = new DevToolsDetailItem { Name = "Opacity", ValueText = "0.5", ValueKind = DevToolsResourceValueKind.Number };
                section.Title = "Properties"; section.ItemsSource = new[] { item };
                int sectionActions = 0;
                section.ActionLabel = "Inspect"; section.ActionCommand = new RelayCommand(() => sectionActions++);
                Layout(host); Text(section, "0.5");
                item.ValueText = "0.75"; Layout(host); Text(section, "0.75");
                Part<DevToolsActionButton>(section, "PART_Action").PerformClick();
                Check(sectionActions == 1, "Detail section action was not invoked");
                Part<DevToolsActionButton>(section, "PART_Header").PerformClick();
                Check(!section.IsExpanded, "Detail section did not collapse");
                Part<DevToolsActionButton>(section, "PART_Header").PerformClick();
                Check(section.IsExpanded, "Detail section did not expand");
                action = true; description = "typed detail source updates, header expansion and action";
                break;
            case DevToolsDetailsList details:
                var value = new DevToolsReadout { Label = "Name", ValueText = "Catalog element" };
                details.Items.Add(value); Layout(host); Text(details, "Catalog element");
                value.ValueText = "Updated element"; Layout(host); Text(details, "Updated element");
                description = "diagnostic detail child presentation and update";
                break;
            case DevToolsXamlView xaml:
                xaml.Text = "<Border Name=\"Catalog\" />"; Layout(host);
                var xamlEditor = Part<TextBox>(xaml, "PART_Editor");
                Check(xamlEditor.Text == xaml.Text && xamlEditor.IsReadOnly,
                    "Diagnostic XAML source was not displayed");
                xaml.Text = "<Border Name=\"UpdatedCatalog\" />"; Layout(host);
                Check(xamlEditor.Text == xaml.Text, "Diagnostic XAML source did not update its existing editor");
                description = "read-only XAML source editor and exact source update";
                break;
            case DevToolsElementSummary summary:
                summary.TypeName = "Button"; summary.ElementName = "CatalogAction";
                summary.BaseTypeName = "ButtonBase"; summary.ShowStatistics = true;
                summary.ChildrenCount = 2; summary.DescendantCount = 3;
                Layout(host); Text(summary, "Button");
                summary.ElementName = "UpdatedAction"; Layout(host);
                Check(Descendants<TextBlock>(summary).Any(t => t.Text.Contains("UpdatedAction", StringComparison.Ordinal)),
                    "Element summary name did not update");
                description = "element identity, statistics and name update";
                break;
            case DevToolsBoxModel box:
                box.ElementWidth = 240; box.ElementHeight = 100;
                box.ElementPadding = new Thickness(8); box.ElementMargin = new Thickness(4);
                Layout(host); Text(box, box.Metrics.SizeText);
                box.ElementWidth = 320; Layout(host); Text(box, box.Metrics.SizeText);
                Check(box.Metrics.Width == 320, "Box model dimensions did not update");
                description = "box-model geometry and updated dimension readouts";
                break;
            case DevToolsSurface surface:
                surface.Kind = DevToolsSurfaceKind.Panel; surface.Heading = "Catalog surface";
                surface.Content = new TextBlock { Text = "Hosted diagnostic content" };
                Layout(host); Text(surface, "Hosted diagnostic content");
                description = "diagnostic panel header and real hosted content";
                break;
            case DevToolsStatusIndicator status:
                status.Foreground = Brushes.Green; status.Width = 12; status.Height = 12;
                status.IsOn = false; Layout(host);
                Check(VisualStateManager.GetCurrentStateName(status, "IndicatorStates") == "Off",
                    "Status indicator did not turn off");
                status.IsOn = true; Layout(host);
                Check(VisualStateManager.GetCurrentStateName(status, "IndicatorStates") == "On",
                    "Status indicator did not turn on");
                description = "semantic status light state and native ink";
                break;
            case DevToolsStackedBar stacked:
                PopulateSegments(stacked); Layout(host);
                Check(Descendants<DevToolsBarSegmentPresenter>(stacked).Count() == 2,
                    "Stacked diagnostic bar did not create both typed segments");
                VerifyStackedSegments(stacked, 1, 3);
                var stackedBefore = Capture(stacked);
                stacked.ItemsSource = new[] { new DevToolsBarSegment(3, Brushes.Green), new DevToolsBarSegment(1, Brushes.Blue) };
                Layout(host); VerifyStackedSegments(stacked, 3, 1);
                Changed(stackedBefore, Capture(stacked), "Stacked segment weights/colors");
                description = "typed proportional segments, exact generated widths, each segment's own native ink and data-driven pixel change";
                break;
            case DevToolsBarSegmentPresenter:
                var segmentOwner = new DevToolsStackedBar(); PopulateSegments(segmentOwner);
                ((Border)host).Child = segmentOwner; Layout(host);
                Check(Descendants<DevToolsBarSegmentPresenter>(segmentOwner).Count() == 2,
                    "Real stacked bar did not generate segment presenters");
                VerifyStackedSegments(segmentOwner, 1, 3);
                description = "actual owner-generated segment presenters, proportional geometry and each target's own native ink";
                break;
            case DevToolsPerformanceBar bar:
                bar.ItemsSource = new[] { new DevToolsPerformanceSegment(.25, DevToolsPerformanceTone.Info),
                    new DevToolsPerformanceSegment(.75, DevToolsPerformanceTone.Success) };
                Layout(host); Check(bar.Items.Count == 2, "Performance strip did not materialize its segments");
                VerifyPerformanceSegments(bar, .25);
                var performanceBefore = Capture(bar);
                bar.ItemsSource = new[] { new DevToolsPerformanceSegment(.75, DevToolsPerformanceTone.Info),
                    new DevToolsPerformanceSegment(.25, DevToolsPerformanceTone.Success) };
                Layout(host); VerifyPerformanceSegments(bar, .75);
                Changed(performanceBefore, Capture(bar), "Performance segment weights");
                description = "typed performance segments, exact proportions, semantic brushes, each segment native ink and updated pixels";
                break;
            case DevToolsDrawApiRow api:
                var apiItem = new DevToolsDrawApiItem { Name = "DrawText", CallsText = "12", TotalText = "1.2", AverageText = "0.1", Fraction = .5 };
                api.Item = apiItem; Layout(host); Text(api, "DrawText");
                apiItem.CallsText = "24"; Layout(host); Text(api, "24");
                description = "typed draw-call statistics and model update";
                break;
            case DevToolsFrameGraph graph:
                var samples = new ObservableCollection<FrameHistory.Sample> { new(2, 3, 1, 6, 0) };
                graph.SamplesSource = samples; graph.DisplayCapacity = 12;
                Layout(host); Check(graph.SampleCount == 1 && graph.LayoutGeometry != null, "Frame graph did not create sample geometry");
                var plot = Part<FrameworkElement>(graph, "PART_Plot");
                var plotBefore = Capture(plot);
                OwnInk(Part<ShapePath>(graph, "PART_Layout"), "Frame graph layout samples");
                OwnInk(Part<ShapePath>(graph, "PART_Render"), "Frame graph render samples");
                OwnInk(Part<ShapePath>(graph, "PART_Present"), "Frame graph present samples");
                samples.Add(new(3, 2, 1, 6, 1)); Layout(host);
                Check(graph.SampleCount == 2 && graph.LayoutGeometry!.Bounds.Width > 0,
                    "Frame graph did not react to its observable samples");
                Changed(plotBefore, Capture(plot), "Observable frame samples in actual plot");
                description = "observable frame samples, all three sample paths' own native ink and actual plot pixel update";
                break;
            case DevToolsPerformanceView performance:
                var metric = new DevToolsPerformanceMetric { Kind = DevToolsPerformanceMetricKind.Meter, Label = "Cache", ValueText = "1 / 2", Fraction = .5 };
                performance.MetricsSource = new[] { metric };
                performance.FrameSummary = new(true, false, 60, 2, 3, 0, 3, DevToolsPerformanceTone.Success);
                int engineCalls = 0; performance.EngineCommand = new RelayCommand(_ => engineCalls++);
                Layout(host); Text(performance, "1 / 2");
                metric.ValueText = "2 / 2"; metric.Fraction = 1; Layout(host); Text(performance, "2 / 2");
                Part<DevToolsActionButton>(performance, "PART_Vello").PerformClick();
                Check(engineCalls == 1 && performance.SelectedEngine == RenderingEngine.Vello,
                    "Performance dashboard engine action did not update its host contract");
                action = true; description = "performance models, live metric update and engine request command";
                break;
            case DevToolsAutomationPeerRow peerRow:
                var peerItem = new DevToolsAutomationItem { PeerName = "Catalog action", ClassName = "Button", Role = "Button" };
                peerRow.Item = peerItem; Layout(host); Text(peerRow, "Catalog action");
                peerItem.PeerName = "Updated action"; Layout(host); Text(peerRow, "Updated action");
                description = "typed accessibility row and live peer name";
                break;
            case DevToolsAutomationView automation:
                var node = new DevToolsAutomationItem { PeerName = "Catalog action", ClassName = "Button", Role = "Button" };
                node.Properties.Add(new("Name", "Catalog action")); node.Patterns.Add("Invoke");
                automation.ItemsSource = new[] { node }; automation.SelectedItem = node;
                int refreshes = 0; automation.RefreshCommand = new RelayCommand(() => refreshes++);
                Layout(host); Text(automation, "Catalog action");
                Part<DevToolsActionButton>(automation, "PART_Refresh").PerformClick();
                Check(refreshes == 1 && automation.HasItems && ReferenceEquals(automation.SelectedItem, node),
                    "Automation diagnostic selection or refresh failed");
                action = true; description = "typed accessibility tree, selection details and refresh command";
                break;
            case DevToolsBreadcrumb breadcrumb:
                var ancestor = new Grid { Name = "CatalogRoot" };
                var crumb = new DevToolsBreadcrumbNode(ancestor);
                breadcrumb.ItemsSource = new[] { crumb };
                Visual? selected = null; breadcrumb.NavigationRequested += (_, e) => selected = e.Target;
                Layout(host);
                Descendants<Button>(breadcrumb).Single(b => b.Command != null).PerformClick();
                Check(ReferenceEquals(selected, ancestor), "Breadcrumb did not navigate to its real visual target");
                action = true; description = "visual breadcrumb projection and navigation command";
                GC.KeepAlive(ancestor);
                break;
            case DevToolsBindingFlow flow:
                var binding = BindingItem(); flow.Item = binding;
                object? revealed = null; flow.RevealSourceCommand = new RelayCommand(value => revealed = value);
                Layout(host); Part<Button>(flow, "PART_SourceButton").PerformClick();
                Check(ReferenceEquals(revealed, binding), "Binding flow source action lost its typed item");
                binding.LastError = "Catalog validation"; Layout(host); Text(flow, "Catalog validation");
                action = true; description = "typed binding flow, status update and endpoint action";
                break;
            case DevToolsBindingsView bindings:
                bindings.BindingsSource = new[] { BindingItem() }; bindings.SelectedElementName = "Catalog target";
                int recordCalls = 0; bindings.ToggleRecordingCommand = new RelayCommand(() => { recordCalls++; bindings.IsRecording = !bindings.IsRecording; });
                Layout(host); Part<DevToolsActionButton>(bindings, "PART_RecordButton").PerformClick();
                Check(bindings.HasBindings && bindings.IsRecording && recordCalls == 1, "Binding recording action failed");
                action = true; description = "typed binding list and recording command/state";
                break;
            case DevToolsEventNode eventNode:
                eventNode.TypeName = "Button"; eventNode.ElementName = "CatalogSource";
                int reveals = 0; eventNode.Command = new RelayCommand(() => reveals++);
                Layout(host); eventNode.PerformClick();
                Check(reveals == 1, "Event route node command failed");
                action = true; description = "routed event node identity and reveal action";
                break;
            case DevToolsEventsView events:
                events.EventsSource = new[] { new DevToolsRoutedEventItem { EventName = "Click" } };
                int resets = 0; events.ResetCommand = new RelayCommand(() => resets++);
                Layout(host); Check(events.HasEvents, "Event view did not observe its entries");
                Part<DevToolsActionButton>(events, "PART_ResetButton").PerformClick();
                Check(resets == 1, "Event reset command failed");
                action = true; description = "typed routed-event entries and reset action";
                break;
            case DevToolsResourceRow resource:
                resource.KeyText = "Accent"; resource.ValueKind = DevToolsResourceValueKind.Brush;
                resource.SwatchBrush = Brushes.Blue; resource.IsWinner = true;
                BindText(resource, DevToolsResourceRow.ValueTextProperty, host, "#FF0000FF");
                description = "resource key, semantic swatch and live value binding";
                break;
            case DevToolsResourcesView resources:
                resources.ItemsSource = new[] { new DevToolsResourceItem { KeyText = "Accent", ValueText = "Blue", IsWinner = true } };
                int resourceRefreshes = 0; resources.RefreshCommand = new RelayCommand(() => resourceRefreshes++);
                Layout(host); Text(resources, "Accent");
                Part<TextBox>(resources, "PART_FilterTextBox").Text = "Accent";
                Part<DevToolsActionButton>(resources, "PART_Refresh").PerformClick();
                Check(resources.FilterText == "Accent" && resourceRefreshes == 1, "Resource filter or refresh failed");
                action = true; description = "resource rows, filter editor and refresh command";
                break;
            case DevToolsPropertyRow property:
                EditProperty(property, host);
                action = true; description = "live dependency-property model and real PropertyGrid editor commit";
                break;
            case DevToolsPropertyGroup group:
                var target = new Border { Name = "OriginalName" };
                var propertyModel = new DevToolsDependencyPropertyModel(target, FrameworkElement.NameProperty);
                group.ItemsSource = new[] { propertyModel }; group.DataContext = target;
                Layout(host);
                var generated = Descendants<DevToolsPropertyRow>(group).Single();
                EditExistingProperty(generated, target, host);
                var expansion = (IExpandCollapseProvider)group.GetAutomationPeer()!.GetPattern(PatternInterface.ExpandCollapse)!;
                expansion.Collapse(); Check(!group.IsExpanded, "Diagnostic property group did not collapse");
                expansion.Expand(); Layout(host); Check(group.IsExpanded, "Diagnostic property group did not expand");
                action = true; description = "generated property editor, dependency-property write-back and expansion provider";
                break;
            case DevToolsTreeItem treeItem:
                treeItem.Content = "Catalog visual"; treeItem.HasChildren = true;
                int expands = 0; treeItem.ExpansionChanged += (_, _) => expands++;
                Layout(host);
                treeItem.RaiseEvent(new KeyEventArgs(UIElement.PreviewKeyDownEvent, Key.Right, ModifierKeys.None, true, false, 1) { Source = treeItem });
                Check(treeItem.IsExpanded && expands == 1, "Diagnostic tree keyboard expansion failed");
                action = true; description = "tree row content and keyboard expansion event";
                break;
            case DevToolsSegmentItem segment:
                var selector = new DevToolsSegmentedSelector();
                ((Border)host).Child = null;
                segment.Content = "Catalog segment"; selector.Items.Add(segment);
                ((Border)host).Child = selector; Layout(host);
                ((ISelectionItemProvider)segment.GetAutomationPeer()!.GetPattern(PatternInterface.SelectionItem)!).Select();
                Check(segment.IsSelected && selector.SelectedIndex == 0, "Hosted segment selection failed");
                action = true; description = "original segment hosted by real selector and selection provider";
                break;
            case DevToolsInspector inspector:
                inspector.TreeContent = new ListBox { ItemsSource = new[] { "Catalog visual" } };
                inspector.DetailsContent = new DevToolsReadout { Label = "Name", ValueText = "Catalog visual" };
                int searches = 0; inspector.SearchTextChanged += (_, _) => searches++;
                Layout(host); Part<TextBox>(inspector, "PART_SearchBox").Text = "Catalog";
                Check(inspector.SearchText == "Catalog" && searches == 1, "Inspector search editor failed");
                action = true; description = "real tree/details content and search editor event";
                break;
            case DevToolsLayoutProfiler profiler:
                profiler.StatsSource = new[] { new DevToolsLayoutStatsItem { Rank = 1, ElementName = "Catalog Grid", MeasureText = "2 calls", MeasureFraction = .5 } };
                Layout(host); Text(profiler, "Catalog Grid");
                description = "typed layout statistics and generated rows";
                break;
            case DevToolsMeasurementView measure:
                if (!DevToolsRulerMeasurement.TryCreate(new(0, 0), new(30, 40), false, out var measurement) || measurement is null)
                    throw new InvalidOperationException("Ruler result creation failed");
                measure.Measurement = measurement; Layout(host);
                Check(measure.HasMeasurement && measurement.Distance == 50, "Ruler result did not populate");
                Text(measure, measurement.DistanceText);
                description = "typed ruler coordinates, distance and result text";
                break;
            case DevToolsColorSampleView sampleView:
                if (!DevToolsColorSample.TryCreate(Colors.Blue, new(3, 4), out var sample) || sample is null)
                    throw new InvalidOperationException("Color sample creation failed");
                sampleView.Sample = sample; Layout(host); Text(sampleView, sample.ArgbHex);
                Check(sampleView.HasSample && sampleView.SwatchBrush is SolidColorBrush { Color: var color } && color == Colors.Blue,
                    "Color sample swatch did not project its typed value");
                description = "typed sampled color, channels and native swatch";
                break;
            case DevToolsToolsView tools:
                int requests = 0;
                tools.ActionCommand = new RelayCommand(value =>
                {
                    Check(value is DevToolsToolRequest { Action: DevToolsToolAction.ToggleRuler }, "Tools command lost its typed request");
                    requests++; tools.ToolMode = DevToolsToolMode.Ruler;
                });
                Layout(host); Part<DevToolsActionButton>(tools, "PART_RulerAction").PerformClick();
                Check(requests == 1 && tools.ToolMode == DevToolsToolMode.Ruler, "Tools action and consumer feedback failed");
                action = true; description = "typed diagnostic tool request and command state feedback";
                break;
            case DevToolsReplView repl:
                int executions = 0;
                repl.ExecuteCommand = new RelayCommand(value =>
                {
                    Check(Equals(value, "42"), "REPL command text changed");
                    executions++; repl.WriteResult("42");
                });
                Layout(host); Part<TextBox>(repl, "PART_InputTextBox").Text = "42";
                Part<DevToolsActionButton>(repl, "PART_Submit").PerformClick();
                Check(executions == 1 && repl.LastError.Length == 0 && repl.History.SequenceEqual(new[] { "42" }) &&
                    repl.InputText.Length == 0 && !repl.IsExecuting,
                    "REPL submission, history or completion state failed");
                var output = Part<Terminal>(repl, "PART_Terminal"); output.SelectAll();
                Check(output.GetSelectedText().Contains("=> 42", StringComparison.Ordinal),
                    "REPL command result did not reach its real terminal");
                action = true; description = "real input editor, submit command, terminal result and history";
                break;
            case DevToolsWorkspace workspace:
                workspace.TargetTitle = "Catalog workspace";
                workspace.InspectorContent = new TextBlock { Text = "Inspector content" };
                workspace.ResourcesContent = new TextBlock { Text = "Resources content" };
                int pageChanges = 0; workspace.SelectedPageChanged += (_, _) => pageChanges++;
                Layout(host); Part<TabControl>(workspace, "PART_Tabs").SelectedIndex = (int)DevToolsPage.Resources;
                Layout(host); Check(workspace.SelectedPage == DevToolsPage.Resources && pageChanges == 1, "Workspace tab selection failed");
                Text(workspace, "Resources content");
                action = true; description = "workspace hosted pages, tab selection and page event";
                break;
            case DebugHudOverlay hud:
                hud.Update(60, 4, 1, 2, 1, 4, "Full", "Software", "Software", 1, 0, 0, 0, 2, "all", 600, 700, 1, 1024, 1, 0, 0);
                Layout(host); Text(hud, "60");
                Check(hud.RenderPathText.Contains("Software", StringComparison.Ordinal), "Debug HUD sample did not update renderer identity");
                description = "diagnostic frame sample and live native timing readouts";
                break;
            default:
                coverage = default; return false;
        }
        Layout(host);
        coverage = new(true, action, true, description);
        return true;
    }

    private static void PopulateSegments(DevToolsStackedBar bar) => bar.ItemsSource = new[]
    {
        new DevToolsBarSegment(1, Brushes.Blue), new DevToolsBarSegment(3, Brushes.Green)
    };

    private static void VerifyStackedSegments(DevToolsStackedBar bar, double firstWeight, double secondWeight)
    {
        var segments = Descendants<DevToolsBarSegmentPresenter>(bar).ToArray();
        Check(segments.Length == 2, "Stacked bar has no two actual segment presenters");
        Check(DevToolsProportionalPanel.GetWeight(segments[0]) == firstWeight &&
            DevToolsProportionalPanel.GetWeight(segments[1]) == secondWeight,
            "Stacked bar lost the typed model weights on its actual containers");
        CheckProportions(segments[0], segments[1], firstWeight / (firstWeight + secondWeight), "Stacked bar");
        Check(segments[0].Background is SolidColorBrush first && segments[1].Background is SolidColorBrush second &&
            first.Color != second.Color, "Stacked bar did not retain its distinct model colors");
        OwnInk(segments[0], "First generated stacked segment");
        OwnInk(segments[1], "Second generated stacked segment");
    }

    private static void VerifyPerformanceSegments(DevToolsPerformanceBar bar, double fraction)
    {
        var segments = Descendants<Border>(bar).Where(part => part.Name == "PART_Segment").ToArray();
        Check(bar.Items.Count == 2 && segments.Length == 2, "Performance strip did not realize both actual template segments");
        CheckProportions(segments[0], segments[1], fraction, "Performance strip");
        Check(segments[0].Background is SolidColorBrush first && segments[1].Background is SolidColorBrush second &&
            first.Color != second.Color, "Performance tones resolved to missing or identical segment brushes");
        OwnInk(segments[0], "Performance Info segment");
        OwnInk(segments[1], "Performance Success segment");
    }

    private static void CheckProportions(FrameworkElement first, FrameworkElement second, double fraction, string name)
    {
        double total = first.ActualWidth + second.ActualWidth;
        Check(total > 0 && first.ActualHeight > 0 && second.ActualHeight > 0 &&
            Math.Abs(first.ActualWidth - total * fraction) < .01,
            $"{name} has incorrect generated geometry: widths={first.ActualWidth}/{second.ActualWidth}, expected first fraction={fraction}");
    }

    private static byte[] Capture(FrameworkElement target) => NativeControlRenderingSmoke.Capture(target,
        RenderContext.Current ?? throw new InvalidOperationException("Diagnostic target has no native rendering context"));

    private static void OwnInk(FrameworkElement target, string name)
    {
        Check(target.Visibility == Visibility.Visible && target.ActualWidth > 0 && target.ActualHeight > 0,
            $"{name} has no visible target geometry: visibility={target.Visibility}, size={target.ActualWidth}x{target.ActualHeight}");
        Check(NativeControlRenderingSmoke.HasInk(Capture(target)),
            $"{name} produced no native pixels when painted without its host background");
    }

    private static void Changed(byte[] before, byte[] after, string name) =>
        Check(!before.AsSpan().SequenceEqual(after), $"{name} did not change actual native pixels");

    private static DevToolsBindingItem BindingItem() => new()
    {
        SourceName = "Catalog source", SourcePath = "Text", TargetName = "Catalog target", TargetProperty = "Text",
        Mode = BindingMode.TwoWay, Status = BindingStatus.Active, CanRevealSource = true, CanRevealTarget = true
    };

    private static void EditProperty(DevToolsPropertyRow row, FrameworkElement host)
    {
        var target = new Border { Name = "OriginalName" };
        row.Model = new DevToolsDependencyPropertyModel(target, FrameworkElement.NameProperty);
        row.DataContext = target;
        Layout(host);
        EditExistingProperty(row, target, host);
    }

    private static void EditExistingProperty(DevToolsPropertyRow row, Border target, FrameworkElement host)
    {
        var editor = Part<PropertyGridEditor>(row, "PART_Editor");
        Check(editor.BeginEdit(), "Dependency-property editor did not begin editing");
        Part<TextBox>(editor, "PART_TextBox").SetCurrentValue(TextBox.TextProperty, "UpdatedName");
        Check(editor.CommitEdit() && target.Name == "UpdatedName", "Dependency-property edit did not update the inspected target");
        target.Name = "SourceName"; Layout(host);
        Check(Part<TextBox>(editor, "PART_TextBox").Text == "SourceName", "Dependency-property source update did not reach its editor");
    }

    private static void BindText(FrameworkElement target, DependencyProperty property, FrameworkElement host, string updated)
    {
        var source = new TextBlock { Text = "Initial value" };
        target.SetBinding(property, new Binding(nameof(TextBlock.Text)) { Source = source });
        Layout(host); var before = Capture(Text(target, "Initial value"));
        source.Text = updated; Layout(host); var after = Capture(Text(target, updated));
        Changed(before, after, $"{target.GetType().Name} text source update");
    }

    private static T Part<T>(FrameworkElement owner, string name) where T : class =>
        owner.FindName(name) as T ?? throw new InvalidOperationException($"{owner.GetType().Name} is missing {name} ({typeof(T).Name})");

    private static TextBlock Text(DependencyObject owner, string expected)
    {
        var candidates = Descendants<TextBlock>(owner).Where(text => text.Text == expected).ToList();
        foreach (var access in Descendants<AccessText>(owner).Where(text => text.Text == expected))
            candidates.AddRange(Descendants<TextBlock>(access).Where(text => text.Text == access.DisplayText));
        foreach (var text in candidates.Distinct())
        {
            if (text.Visibility == Visibility.Visible && text.ActualWidth > 0 && text.ActualHeight > 0 &&
                NativeControlRenderingSmoke.HasInk(Capture(text)))
                return text;
        }
        throw new InvalidOperationException($"{owner.GetType().Name} did not paint '{expected}' in an actual text target; " +
            $"actual: {string.Join(" | ", Descendants<TextBlock>(owner).Select(text => $"'{text.Text}' {text.ActualWidth}x{text.ActualHeight} {text.Visibility} foreground={text.Foreground?.GetType().Name ?? "null"}").Take(16))}");
    }
}
