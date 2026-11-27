using System.Collections.Specialized;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

/// <summary>Presents collections whose templates contain independently accessible controls.</summary>
public sealed class WorkItemsControl : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new InteractiveItemsPeer(this);

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        UIElementAutomationPeer.FromElement(this)?.ResetChildrenCache();
    }

    private sealed class InteractiveItemsPeer(WorkItemsControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }
}
