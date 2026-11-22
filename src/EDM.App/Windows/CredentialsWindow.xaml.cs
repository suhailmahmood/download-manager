using System.Text;
using System.Windows;

namespace EDM.App.Windows;

/// <summary>Asks for a user name and password when a server answers 401. Result is an HTTP Basic header value.</summary>
public partial class CredentialsWindow : Window
{
    public string? Header { get; private set; }

    public CredentialsWindow(string url)
    {
        InitializeComponent();
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        Site.Text = (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url) + " needs a user name and password for this download.";
        Loaded += (_, _) => UserBox.Focus();
    }

    void Ok_Click(object s, RoutedEventArgs e)
    {
        if (UserBox.Text.Length == 0) { UserBox.Focus(); return; }
        Header = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(UserBox.Text + ":" + PassBox.Password));
        DialogResult = true;
    }
}
