using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hub.App;

// The API page: what the apps spent today against the day limit, the credit left, the last paid calls.
public sealed partial class MainWindow
{
    private static string Usd(decimal v) => v == Math.Floor(v) ? $"${v:0}" : $"${v:0.00}";

    private void RefreshApi()
    {
        var t = host.Money.Today();
        var spent = t.SpentUsd is decimal s ? $"${s:0.00}" : "$?";
        ApiTab.Text = $"API {spent} / {Usd(t.LimitUsd)}";
        SpentText.Text = $"Spent today {spent} of {Usd(t.LimitUsd)}" + (t.Holds.Count > 0 ? $"\nSet aside: {Usd(t.HeldUsd)} ({t.Holds.Count})" : "");
        SpentBar.Maximum = (double)Math.Max(t.LimitUsd, 0.01m);
        SpentBar.Value = (double)Math.Min(t.SpentUsd ?? 0, Math.Max(t.LimitUsd, 0.01m));
        if (ApiPage.Visibility == Visibility.Visible) RefreshCredit();   // the credit file only while its page shows (opening the page refreshes)
        ApiProblem.Text = t.Problem ?? "";
        ApiProblem.Visibility = t.Problem is null ? Visibility.Collapsed : Visibility.Visible;

        var key = string.Join("|", t.Recent.Select(c => $"{c.At}{c.App}{c.Usd}"));
        if (!callsDrawn.Changed(key)) return;
        CallsList.Children.Clear();
        foreach (var c in t.Recent)
            CallsList.Children.Add(new TextBlock
            {
                Text = $"{(c.At is { } at ? at.ToLocalTime().ToString("HH:mm") : "--:--")}  {c.App}{(c.What.Length > 0 ? " - " + c.What : "")} - ${c.Usd:0.00}",
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        if (t.Recent.Count == 0)
            CallsList.Children.Add(new TextBlock { Text = "No paid calls today", Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
    }

    private async void ChangeLimit_Click(object sender, RoutedEventArgs e)
    {
        var box = new NumberBox { Header = "Most the Claude API may cost a day, all apps together ($0 - $100)", Minimum = 0, Maximum = 100,
            Value = (double)host.Money.Today().LimitUsd, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, SmallChange = 1 };
        if (await Ask("Change the API day limit", box, "Save") != ContentDialogResult.Primary || double.IsNaN(box.Value)) return;
        var usd = Math.Round((decimal)box.Value, 2);
        var r = host.Money.SetLimit(usd, "hub app");
        if (!r.Ok) await Tell("Couldn't change it", r.Why ?? "");
        RefreshApi();
    }

    private void RefreshCredit()
    {
        var c = host.Credits.View();
        if (c is null)
        {
            CreditText.Text = "Not entered yet. Type the balance and its expiry date from the Claude console; the hub then takes off what the apps spend.";
            return;
        }
        var when = c.EnteredAt.ToLocalTime().ToString("MMM d HH:mm");
        var lines = new List<string>
        {
            $"{Usd(c.LeftUsd)} left - {Usd(c.EnteredUsd)} entered {when}, {Usd(c.UsedUsd)} used since",
            c.Expired ? $"Expired {c.Expires:MMM d} - enter the new balance"
                : $"Expires {c.Expires:MMM d} ({(c.DaysLeft == 1 ? "today is the last day" : $"{c.DaysLeft} days")}) - about {Usd(c.PerDayUsd)} a day uses it all",
        };
        if (c.Problem is not null) lines.Add($"Can't count the use: {c.Problem}");
        CreditText.Text = string.Join("\n", lines);
    }

    private async void EnterCredit_Click(object sender, RoutedEventArgs e)
    {
        // Plain text boxes, so any amount and date can be typed as written: "$250" and "Jan 31" / "1/31" - the line under
        // the date shows how it is read.
        var now = host.Credits.View();
        var today = host.Credits.TodayDate;
        var amount = new TextBox { Header = "Balance left now", PlaceholderText = "e.g. $250.75",
            Text = now is null ? "" : $"{now.LeftUsd:0.00}" };
        var date = new TextBox { Header = "Expires (last day it can be used)", PlaceholderText = "e.g. Jan 31 or 1/31",
            Text = now is null || now.Expired ? "" : now.Expires.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture) };
        var readAs = new TextBlock { Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        void Show()
        {
            var d = ApiCredits.ParseExpiry(date.Text, today);
            readAs.Text = date.Text.Trim().Length == 0 ? "" : d is { } x
                ? $"Read as {x.ToString("ddd MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)} ({x.DayNumber - today.DayNumber + 1} days, today counted)"
                : "Not a date yet - try Jan 31 or 1/31";
        }
        date.TextChanged += (_, _) => Show();
        Show();
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(amount);
        panel.Children.Add(date);
        panel.Children.Add(readAs);
        if (await Ask("Enter the API credit", panel, "Save") != ContentDialogResult.Primary) return;
        var usd = ApiCredits.ParseUsd(amount.Text);
        var exp = ApiCredits.ParseExpiry(date.Text, today);
        if (usd is null || exp is null)
        {
            await Tell("Not saved", usd is null ? $"\"{amount.Text}\" isn't an amount - type it like $250.75."
                : $"\"{date.Text}\" isn't a date - type it like Jan 31 or 1/31.");
            return;
        }
        var r = host.Credits.Set(Math.Round(usd.Value, 2), exp.Value);
        if (!r.Ok) await Tell("Not saved", r.Why ?? "");
        RefreshCredit();
    }
}
