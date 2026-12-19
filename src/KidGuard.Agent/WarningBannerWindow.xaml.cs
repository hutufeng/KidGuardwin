using System.ComponentModel;
using System.Windows;

namespace KidGuard.Agent;

public partial class WarningBannerWindow : Window
{
    public WarningBannerWindow()
    {
        InitializeComponent();
        PositionBottomRight();
    }

    public void UpdateMessage(string message)
    {
        MessageText.Text = message;
        PositionBottomRight();
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
    }

    private void DismissBtn_Click(object sender, RoutedEventArgs e) => Hide();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
