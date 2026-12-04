using System.Windows;
using ConsoleCowboy.Core;

namespace ConsoleCowboy.Views;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        Heading.Text = $"Console Cowboy {typeof(AboutDialog).Assembly.GetName().Version?.ToString(3)}";
        Details.Text =
            $"Connections: {AppPaths.ConnectionsFile}\nKnown hosts: {AppPaths.KnownHostsFile}\n\n" +
            "Built with SSH.NET, xterm.js, Microsoft Edge WebView2 and the Windows Remote Desktop control. " +
            "See LICENSE.txt and THIRD-PARTY-NOTICES.txt in the program folder.";
    }
}
