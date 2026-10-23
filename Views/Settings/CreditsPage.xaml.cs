using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Navigation;

namespace ControlUp.Views.Settings
{
    public partial class CreditsPage : UserControl
    {
        public CreditsPage()
        {
            InitializeComponent();
        }

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }
    }
}
