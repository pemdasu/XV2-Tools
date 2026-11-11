using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using LB_Common.Forms;
using Xv2CoreLib.Iggy;

namespace IggyEditor.ViewModel
{
    /// <summary>
    /// Base of the property panel view models. Setters make the edit through Model.Edits, which adds the undo step.
    /// The window builds new view models after every edit, so the getters always read the current model.
    /// </summary>
    public abstract class PropertyViewModel : ObservableObject
    {
        //A failed edit leaves the model as it was, so the panel shows the old value again
        protected void Edit(string name, Action edit)
        {
            if (!RunEdit($"Edit {name}", edit))
                OnPropertyChanged(string.Empty);
        }

        /// <summary>Runs an edit. Edits that break a rule throw InvalidOperationException, and the message is shown. False then.</summary>
        public static bool RunEdit(string title, Action edit)
        {
            try
            {
                edit();
                return true;
            }
            catch (InvalidOperationException ex)
            {
                MessagePrompt.Show(ex.Message, title, MessagePromptButtons.OK, MessagePromptIcon.Error);
                return false;
            }
        }

        //Rounded so a value that only differs in the last float digits is not an edit
        protected static double Round(double value) => Math.Round(value, 4);
    }

    public class InfoRow
    {
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class TimelineInfo
    {
        public int Frames { get; }
        public int Commands { get; }
        public int Places { get; }
        public List<InfoRow> Labels { get; }
        public bool HasLabels => Labels.Count > 0;

        public TimelineInfo(List<IggyTimelineCommand> commands)
        {
            Frames = IggyTimeline.GetFrameCount(commands);
            Commands = commands.Count;
            Places = commands.OfType<IggyPlace>().Count();
            Labels = IggyTimeline.GetLabels(commands).Select(label => new InfoRow() { Name = label.Name, Value = $"Frame {label.Frame + 1}" }).ToList();
        }
    }
}
