using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AiKeypad;

internal static class ApprovalView
{
    internal static Border Create(bool enabled, Action open, Action<KeyAction> approve)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(Loc.Get("approval.allow")));
        var buttons = new List<Button>();
        var actions = new[] { KeyAction.Approve, KeyAction.ApproveSession, KeyAction.ApproveAlways, KeyAction.Reject };
        var labels = new[] { "action.approve", "action.approveSession", "action.approveAlways", "action.reject" };
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            var button = Option(i, Loc.Get(labels[i]));
            button.Click += (_, _) => { if (button.IsEnabled) approve(action); };
            button.Tag = action;
            buttons.Add(button); stack.Children.Add(button);
        }
        var openButton = SoftUi.Row(SoftUi.Text(Loc.Get("approval.openChat"), 12, "Text", true));
        openButton.HorizontalAlignment = HorizontalAlignment.Right;
        openButton.Click += (_, _) => open();
        var help = SoftUi.Columns([-1, 0], SoftUi.Text(Loc.Get("approval.openFirst"), 11, "Secondary"), openButton);
        help.ColumnDefinitions[1].Width = GridLength.Auto;
        help.Height = 26;
        stack.Children.Add(help);
        var panel = new Border { Child = stack, Padding = new(12, 4, 12, 4), Margin = new(0, 2, 0, 2), CornerRadius = new(10) };
        panel.SetResourceReference(Border.BackgroundProperty, "Selection");
        void Enable(bool on)
        {
            foreach (var button in buttons) button.IsEnabled = on;
            help.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }
        panel.Tag = (Action<bool>)Enable; Enable(enabled);
        return panel;
    }

    private static TextBlock Heading(string text)
    {
        var title = SoftUi.Text(text, 13, "Text");
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        title.LineHeight = 18; title.MaxHeight = 54;
        title.Margin = new(0, 1, 0, 3);
        title.ToolTip = title.Text;
        return title;
    }

    private static Button Option(int index, string text)
    {
        var label = SoftUi.Text(text, 13, "Ink");
        label.TextWrapping = TextWrapping.Wrap;
        label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        label.LineHeight = 18; label.MaxHeight = 36;
        label.Margin = new(0, 4, 0, 4);
        var number = SoftUi.Text((index + 1).ToString(), 12, "KeySecondary", true);
        var row = SoftUi.Columns([24, -1], number, label);
        row.Margin = new(5, 0, 5, 0);
        var button = new SoftButton { Content = row, CornerRadius = new(11), MinHeight = 30, Margin = new(0, 0, 0, 2),
            ToolTip = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 },
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        label.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { Source = button });
        button.IsEnabledChanged += (_, _) => number.SetResourceReference(TextBlock.ForegroundProperty, button.IsEnabled ? "KeySecondary" : "Disabled");
        AutomationProperties.SetName(button, label.Text);
        return button;
    }
}
