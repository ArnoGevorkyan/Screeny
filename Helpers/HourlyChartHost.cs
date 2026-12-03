using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using System.Linq;

namespace ScreenTimeTracker.Helpers;

public sealed class HourlyChartHost : Grid
{
    private IReadOnlyList<(string Hour, string Duration)> _bars = [];

    internal void SetBars(IReadOnlyList<(string Hour, string Duration)> bars)
    {
        if (_bars.SequenceEqual(bars)) return;
        _bars = bars;
        if (FrameworkElementAutomationPeer.FromElement(this) is ChartPeer peer)
            peer.UpdateBars();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartPeer(this);

    private sealed class ChartPeer : FrameworkElementAutomationPeer
    {
        private readonly HourlyChartHost _host;
        private List<AutomationPeer> _children = [];

        internal ChartPeer(HourlyChartHost host) : base(host)
        {
            _host = host;
            UpdateBars(notify: false);
        }

        protected override string GetNameCore() => "Hourly usage";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override bool IsControlElementCore() => _children.Count != 0;
        protected override bool IsContentElementCore() => _children.Count != 0;
        protected override IList<AutomationPeer> GetChildrenCore() => _children;

        internal void UpdateBars(bool notify = true)
        {
            var existing = _children.Cast<BarPeer>().ToDictionary(peer => peer.Hour);
            var children = new List<AutomationPeer>(_host._bars.Count);
            foreach (var (hour, duration) in _host._bars)
            {
                if (!existing.TryGetValue(hour, out var peer))
                    peer = new BarPeer(_host, hour, duration);
                else
                    peer.UpdateDuration(duration);
                children.Add(peer);
            }

            if (_children.SequenceEqual(children)) return;
            _children = children;
            if (notify)
                RaiseStructureChangedEvent(AutomationStructureChangeType.ChildrenInvalidated, null);
        }
    }

    private sealed class BarPeer(HourlyChartHost host, string hour, string duration) : FrameworkElementAutomationPeer(host)
    {
        private string _duration = duration;
        internal string Hour { get; } = hour;

        protected override string GetNameCore() => $"{Hour}, {_duration}";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        protected override IList<AutomationPeer> GetChildrenCore() => [];

        internal void UpdateDuration(string value)
        {
            if (_duration == value) return;
            var oldName = GetNameCore();
            _duration = value;
            RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, oldName, GetNameCore());
        }
    }
}
