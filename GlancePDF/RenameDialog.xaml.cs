using System.Windows;
using System.Windows.Input;

namespace GlancePDF
{
    /// <summary>
    /// ファイル名を入力するためのシンプルなダークテーマのダイアログ。
    /// </summary>
    public partial class RenameDialog : Window
    {
        /// <summary>入力された新しいファイル名（拡張子なし）を取得します。</summary>
        public string NewFileName => NameTextBox.Text.Trim();

        public RenameDialog(string currentNameWithoutExtension)
        {
            InitializeComponent();
            NameTextBox.Text = currentNameWithoutExtension;

            Loaded += (_, _) =>
            {
                NameTextBox.Focus();
                NameTextBox.SelectAll();
            };
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void NameTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (OkButton != null)
            {
                OkButton.IsEnabled = !string.IsNullOrWhiteSpace(NameTextBox.Text);
            }
        }

        private void OkButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
