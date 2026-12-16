using System.Runtime.CompilerServices;
using Jalium.UI.Controls;

namespace Jalium.UI.Tests;

public sealed class ResourceDictionaryOwnerLifetimeTests
{
    [Fact]
    public void SharedDictionaryDoesNotRetainRetiredContentTreesWithoutADispatcherPump()
    {
        var resources = new ResourceDictionary { ["Size"] = 16d };
        var host = new ContentControl();
        var references = new List<WeakReference<FrameworkElement>>();
        for (int round = 0; round < 4; round++)
            references.AddRange(AttachAndRetirePage(host, resources));

        for (int round = 0; round < 3; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.All(references, reference => Assert.False(reference.TryGetTarget(out _)));
        resources["Size"] = 18d;
        GC.KeepAlive(host);
        GC.KeepAlive(resources);
    }

    [Fact]
    public void LiveDetachedOwnersStillRefreshResourcesAfterCollection()
    {
        var resources = new ResourceDictionary { ["Size"] = 16d };
        var child = new TextBlock { Text = "live" };
        var owner = new ResourceOwner { Resources = resources, Child = child };
        child.SetResourceReference(TextBlock.FontSizeProperty, "Size");
        Assert.False(owner.IsLoaded);
        Assert.Equal(16, child.FontSize);
        owner.Notifications = 0;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        resources["Size"] = 21d;

        Assert.Equal(1, owner.Notifications);
        Assert.Equal(21, child.FontSize);
        GC.KeepAlive(owner);
    }

    [Fact]
    public void ReplacingResourcesUnsubscribesOldDictionariesAndDoesNotDuplicateNotifications()
    {
        var first = new ResourceDictionary { ["Size"] = 16d };
        var second = new ResourceDictionary { ["Size"] = 24d };
        var child = new TextBlock { Text = "live" };
        var owner = new ResourceOwner { Resources = first, Child = child };
        child.SetResourceReference(TextBlock.FontSizeProperty, "Size");
        for (int round = 0; round < 4; round++)
        {
            owner.Resources = second;
            owner.Resources = first;
        }
        owner.Resources = second;
        owner.Notifications = 0;

        first["Size"] = 30d;
        Assert.Equal(0, owner.Notifications);
        Assert.Equal(24, child.FontSize);
        second["Size"] = 28d;
        Assert.Equal(1, owner.Notifications);
        Assert.Equal(28, child.FontSize);
        owner.Resources = second;
        Assert.Equal(1, owner.Notifications);
    }

    [Fact]
    public void TheManagerDoesNotRetainAnUnreferencedDictionaryOrItsOwner()
    {
        var references = ObserveOwnerAndDictionary();
        for (int round = 0; round < 3; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.All(references, reference => Assert.False(reference.TryGetTarget(out _)));
    }

    [Fact]
    public void AssigningTheFirstLocalDictionaryInvalidatesCachedAncestorLookups()
    {
        var child = new TextBlock { Text = "live" };
        var owner = new ResourceOwner { Child = child };
        var ancestor = new Border
        {
            Resources = new ResourceDictionary { ["Size"] = 16d },
            Child = owner
        };
        child.SetResourceReference(TextBlock.FontSizeProperty, "Size");
        Assert.Equal(16, child.FontSize);
        owner.Resources = new ResourceDictionary { ["Size"] = 24d };
        Assert.Equal(24, child.FontSize);
        GC.KeepAlive(ancestor);
    }

    [Fact]
    public void AResourceNotificationCanReplaceItsDictionaryWithoutRetainingTheOldSource()
    {
        var first = new ResourceDictionary { ["Size"] = 16d };
        var second = new ResourceDictionary { ["Size"] = 24d };
        var child = new TextBlock { Text = "live" };
        var owner = new ResourceOwner { Resources = first, Child = child };
        child.SetResourceReference(TextBlock.FontSizeProperty, "Size");
        owner.ResourcesChanged += (_, _) =>
        {
            if (ReferenceEquals(owner.Resources, first)) owner.Resources = second;
        };
        first["Size"] = 18d;
        Assert.Same(second, owner.Resources);
        Assert.Equal(24, child.FontSize);
        owner.Notifications = 0;
        first["Size"] = 20d;
        Assert.Equal(0, owner.Notifications);
        second["Size"] = 28d;
        Assert.Equal(1, owner.Notifications);
        Assert.Equal(28, child.FontSize);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object>[] ObserveOwnerAndDictionary()
    {
        var owner = new ResourceOwner();
        owner.Resources["Size"] = 16d;
        return [new(owner), new(owner.Resources)];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<FrameworkElement>[] AttachAndRetirePage(ContentControl host, ResourceDictionary resources)
    {
        var text = new TextBlock { Text = "retired" };
        var content = new StackPanel();
        content.Children.Add(text);
        var presenter = new ContentPresenter { Resources = resources, Content = content };
        host.Content = presenter;
        presenter.Measure(new Size(400, 300));
        var references = new WeakReference<FrameworkElement>[] { new(presenter), new(content), new(text) };
        host.Content = null;
        return references;
    }

    private sealed class ResourceOwner : Border
    {
        internal int Notifications;
        protected override void OnResourcesChanged()
        {
            Notifications++;
            base.OnResourcesChanged();
        }
    }
}
