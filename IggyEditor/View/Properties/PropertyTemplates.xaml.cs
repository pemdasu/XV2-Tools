using System;
using System.Windows;
using System.Windows.Controls;

namespace IggyEditor.View.Properties
{
    public partial class PropertyTemplates : ResourceDictionary
    {
        public PropertyTemplates()
        {
            InitializeComponent();
        }

        //Typed names apply on focus loss or Enter, so each name is one undo step. A picked font applies at once.
        private void FontClass_DropDownClosed(object sender, EventArgs e)
        {
            ((ComboBox)sender).GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
        }
    }
}
