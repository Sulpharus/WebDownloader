using System.Windows;
using WebDownloader.Services;

namespace WebDownloader.Views;

public partial class InputDialog : Window
{
    public string Value => ValueBox.Text.Trim();

    public InputDialog(string title, string prompt, string initial)
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);
        Title = title;
        PromptText.Text = prompt;
        ValueBox.Text = initial;
        Loaded += (_, _) => { ValueBox.Focus(); ValueBox.SelectAll(); };
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
