using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using Windows.UI.ViewManagement;

namespace ScreenTimeTracker.Helpers
{
    public class DatePickerPopup
    {
        private const double PopupWidth = 510;
        private const double CalendarDayMinHeight = 46;

        private readonly Window _owner;
        private static readonly (string Label, Func<DateTime, Selection> GetSelection)[] Presets =
        [
            ("Today", today => new Selection(today)),
            ("Yesterday", today => new Selection(today.AddDays(-1))),
            ("Last 7 days", today => new Selection(today.AddDays(-6), today)),
            ("Last 30 days", today => new Selection(today.AddDays(-29), today)),
            ("This month", today => new Selection(new DateTime(today.Year, today.Month, 1), today))
        ];
        private readonly List<Button> _presetButtons = new();
        private (Popup Popup, CalendarView Calendar, TextBlock Caption, DateTime Today)? _view;
        private Selection _draft;
        private string? _draftPreset;

        internal string? CommittedPreset { get; private set; }

        public event EventHandler<DateTime>? SingleDateSelected;
        public event EventHandler<(DateTime Start, DateTime End)>? DateRangeSelected;
        public event EventHandler? PopupClosed;

        private readonly record struct Selection(DateTime Start, DateTime? End = null);

        internal static string? GetPresetLabel(DateTime start, DateTime? end, DateTime today, string? preferredLabel = null)
        {
            var selection = new Selection(start, end);
            string? match = null;
            foreach (var (label, getSelection) in Presets)
            {
                if (getSelection(today) != selection) continue;
                if (label == preferredLabel) return label;
                match ??= label;
            }
            return match;
        }

        internal static string FormatPeriod(DateTime start, DateTime? end)
        {
            if (end is not DateTime last || last == start) return start.ToString("MMM d, yyyy");

            var first = start.ToString(start.Year == last.Year ? "MMM d" : "MMM d, yyyy");
            return $"{first} – {last:MMM d, yyyy}";
        }

        public DatePickerPopup(Window owner)
        {
            _owner = owner;
        }

        public void ShowDatePicker(object sender, DateTime currentDate, DateTime? currentEndDate, bool isDateRange)
        {
            if (sender is not Button anchor)
                return;

            var today = DateTime.Today;
            if (_view is not { } view || view.Today != today)
                _view = CreatePopup(today);
            var (popup, calendar, caption, _) = _view.Value;
            _draft = new Selection(currentDate, isDateRange ? currentEndDate : null);
            _draftPreset = CommittedPreset;

            var date = new DateTimeOffset(_draft.Start);
            calendar.SelectedDatesChanged -= CalendarSelectedDatesChanged;
            try
            {
                calendar.SelectedDates.Clear();
                calendar.SelectionMode = _draft.End.HasValue
                    ? CalendarViewSelectionMode.Multiple : CalendarViewSelectionMode.Single;
                for (var day = _draft.Start; day <= (_draft.End ?? _draft.Start); day = day.AddDays(1))
                    calendar.SelectedDates.Add(new DateTimeOffset(day));
                calendar.SetDisplayDate(date);
            }
            finally
            {
                calendar.SelectedDatesChanged += CalendarSelectedDatesChanged;
            }

            RenderSelection(caption);
            popup.XamlRoot = _owner.Content.XamlRoot;
            var belowAnchor = anchor.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, anchor.ActualHeight));
            popup.HorizontalOffset = Math.Min(belowAnchor.X, _owner.Bounds.Width - PopupWidth - 20);
            popup.VerticalOffset = belowAnchor.Y + 12;
            var scroll = (ScrollViewer)popup.Child;
            scroll.MaxHeight = Math.Max(0, popup.XamlRoot.Size.Height - popup.VerticalOffset);
            popup.IsOpen = true;
        }

        private (Popup, CalendarView, TextBlock, DateTime) CreatePopup(DateTime today)
        {
            _presetButtons.Clear();
            var resources = Application.Current.Resources;
            var root = new Grid
            {
                Style = (Style)resources["DatePickerSurfaceStyle"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(13.6, 16, 13.6, 16),
                Width = PopupWidth,
                MaxHeight = 540,
                ColumnSpacing = 10.2,
                RowSpacing = 8
            };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(127.5) });
            for (int i = 0; i < 3; i++)
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var popup = new Popup
            {
                IsLightDismissEnabled = true,
                Child = new ScrollViewer
                {
                    Content = root,
                    VerticalScrollMode = ScrollMode.Enabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            };
            popup.Opened += (_, _) => ((ScrollViewer)popup.Child).ChangeView(null, 0, null, true);
            popup.Closed += (_, _) => PopupClosed?.Invoke(this, EventArgs.Empty);

            var presets = new StackPanel { Spacing = 4 };
            Grid.SetColumn(presets, 1);
            root.Children.Add(presets);
            foreach (var (label, getSelection) in Presets)
                AddPreset(label, getSelection);

            var calendar = new CalendarView
            {
                MaxDate = new DateTimeOffset(new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month))),
                FirstDayOfWeek = Windows.Globalization.DayOfWeek.Monday,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                MinHeight = 320,
                CalendarViewDayItemStyle = new Style(typeof(CalendarViewDayItem))
                {
                    Setters = { new Setter(FrameworkElement.MinHeightProperty, CalendarDayMinHeight) }
                },
                CalendarIdentifier = "GregorianCalendar",
                IsGroupLabelVisible = true,
                IsTodayHighlighted = true
            };
            calendar.CalendarViewDayItemChanging += (_, args) =>
            {
                if (!args.InRecycleQueue)
                    args.Item.IsBlackout = args.Item.Date.Date > today;
            };
            calendar.SelectedDatesChanged += CalendarSelectedDatesChanged;
            root.Children.Add(calendar);

            var caption = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = resources["BodyStrongTextBlockStyle"] as Style
            };
            AutomationProperties.SetAutomationId(caption, "DatePickerCaption");
            var captionBorder = new Border
            {
                Style = (Style)resources["DatePickerCaptionSurfaceStyle"],
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Child = caption
            };
            Grid.SetRow(captionBorder, 1);
            Grid.SetColumnSpan(captionBorder, 2);
            root.Children.Add(captionBorder);

            var theme = ThemeSettings.CreateForWindowId(_owner.AppWindow.Id);
            var colors = new UISettings();
            popup.Opened += (_, _) =>
            {
                theme.Changed += ContrastChanged;
                ApplyContrast();
            };
            popup.Closed += (_, _) => theme.Changed -= ContrastChanged;

            var actions = new Grid { ColumnSpacing = 8 };
            Grid.SetRow(actions, 2);
            Grid.SetColumnSpan(actions, 2);
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Stretch };
            cancel.Click += (_, _) => popup.IsOpen = false;
            actions.Children.Add(cancel);

            var done = new Button
            {
                Content = "Done",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = resources["AccentButtonStyle"] as Style
            };
            done.Click += (_, _) => Apply(popup, _draft, _draftPreset);
            Grid.SetColumn(done, 1);
            actions.Children.Add(done);
            root.Children.Add(actions);

            return (popup, calendar, caption, today);

            void ContrastChanged(ThemeSettings sender, object args) =>
                root.DispatcherQueue.TryEnqueue(() =>
                {
                    if (popup.IsOpen) ApplyContrast();
                });

            void ApplyContrast()
            {
                if (theme.HighContrast)
                {
                    var surface = new SolidColorBrush(colors.UIElementColor(UIElementType.Window));
                    var ink = new SolidColorBrush(colors.UIElementColor(UIElementType.WindowText));
                    root.Background = captionBorder.Background = surface;
                    root.BorderBrush = caption.Foreground = ink;
                    return;
                }

                root.ClearValue(Grid.BackgroundProperty);
                root.ClearValue(Grid.BorderBrushProperty);
                captionBorder.ClearValue(Border.BackgroundProperty);
                caption.ClearValue(TextBlock.ForegroundProperty);
            }

            void AddPreset(string label, Func<DateTime, Selection> getSelection)
            {
                var button = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                button.Click += (_, _) => Apply(popup, getSelection(DateTime.Today), label);
                presets.Children.Add(button);
                _presetButtons.Add(button);
            }
        }

        private void CalendarSelectedDatesChanged(CalendarView sender, CalendarViewSelectedDatesChangedEventArgs args)
        {
            if (_view is not { } view)
                return;

            var wasRange = _draft.End.HasValue;
            DateTimeOffset date;
            if (args.AddedDates.Count > 0)
                date = args.AddedDates[0];
            else if (wasRange && args.RemovedDates.Count == 1)
                date = args.RemovedDates[0];
            else
                return;

            _draft = new Selection(date.Date);
            _draftPreset = null;
            if (wasRange)
            {
                sender.SelectedDatesChanged -= CalendarSelectedDatesChanged;
                try
                {
                    sender.SelectedDates.Clear();
                    sender.SelectionMode = CalendarViewSelectionMode.Single;
                    sender.SelectedDates.Add(date);
                }
                finally
                {
                    sender.SelectedDatesChanged += CalendarSelectedDatesChanged;
                }
            }
            RenderSelection(view.Caption);
        }

        private void RenderSelection(TextBlock caption)
        {
            var today = DateTime.Today;
            var resources = Application.Current.Resources;
            var accent = resources["AccentButtonStyle"] as Style;
            var normal = resources["DefaultButtonStyle"] as Style;
            var label = GetPresetLabel(_draft.Start, _draft.End, today, _draftPreset);
            foreach (var button in _presetButtons)
                button.Style = Equals(button.Content, label) ? accent : normal;

            caption.Text = label ?? FormatPeriod(_draft.Start, _draft.End);
        }

        private void Apply(Popup popup, Selection selection, string? preset)
        {
            CommittedPreset = preset;
            if (selection.End is DateTime end)
                DateRangeSelected?.Invoke(this, (selection.Start, end));
            else
                SingleDateSelected?.Invoke(this, selection.Start);

            popup.IsOpen = false;
        }
    }
}
