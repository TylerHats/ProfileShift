using System;
using System.Windows;
using ProfileShift.Core;
using ProfileShift.Utilities;

namespace ProfileShift.UI.Views
{
    public partial class NetworkAuthModal : Window
    {
        public string ConnectedUncPath { get; private set; } = string.Empty;

        public NetworkAuthModal(string? initialUncPath = null)
        {
            InitializeComponent();
            SourceInitialized += (_, _) => DwmHelper.EnableDarkModeTitleBar(this);
            if (!string.IsNullOrWhiteSpace(initialUncPath) && initialUncPath.StartsWith(@"\\", StringComparison.Ordinal))
                TxtUncPath.Text = initialUncPath;
        }

        private void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            string unc = TxtUncPath.Text.Trim().TrimEnd('\\');
            string user = TxtUsername.Text.Trim();
            string pass = PwdPassword.Password;

            if (!unc.StartsWith(@"\\", StringComparison.Ordinal))
            {
                LblError.Text = "Please enter a valid UNC path starting with \\\\.";
                return;
            }

            if (NetworkAuthHelper.ConnectToShare(unc, user, pass, out string error))
            {
                ConnectedUncPath = unc;
                DialogResult = true;
                Close();
            }
            else
            {
                LblError.Text = string.IsNullOrEmpty(error) ? "Failed to connect to network share." : error;
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
