using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LB_Common.Styles
{
    public partial class ToolStyles : ResourceDictionary
    {
        public ToolStyles()
        {
            InitializeComponent();
        }

        //MahApps 2.4.11 workaround: Enter commits the value, then the "\r" text input that follows marks the box as typed in again.
        //A box marked as typed in ignores later Value changes, so undo or another selection would leave the old number shown.
        //Delete when a MahApps update resets that mark after Enter.
        private void PropertyNumber_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (e.Text == "\r")
                e.Handled = true;
        }

        private void PropertyText_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter)
                return;

            switch (sender)
            {
                case TextBox box when !box.AcceptsReturn:
                    box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                    break;
                case ComboBox combo:
                    combo.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                    break;
            }
        }
    }
}
