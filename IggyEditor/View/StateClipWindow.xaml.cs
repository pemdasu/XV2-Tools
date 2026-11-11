using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using IggyEditor.Model;
using IggyEditor.ViewModel;
using LB_Common.Forms;
using LB_Common.Mvvm;
using Xv2CoreLib.Iggy;

namespace IggyEditor.View
{
    public partial class StateClipWindow : AutoObservableWindow
    {
        public static Array Presets { get; } = Enum.GetValues(typeof(StatePreset));
        public static Array Ends { get; } = Enum.GetValues(typeof(StateEnd));
        public static List<KeyValuePair<int, string>> Keys { get; } = StateClipSpec.GameKeys.Select(key => new KeyValuePair<int, string>(key.Code, key.Name)).ToList();

        private readonly IggyDocument document;
        private readonly int ownerId, frame;
        private readonly float x, y;

        public string InstanceName { get; set; } = "myClip";
        public int ArtId { get; set; }
        public string CallbackName { get; set; } = "SetMyClipState";
        public List<KeyValuePair<int, string>> Arts { get; }
        public ObservableCollection<ClipState> States { get; } = new ObservableCollection<ClipState>()
        {
            new ClipState() { Name = "idle", Length = 10, Preset = StatePreset.Hold, End = StateEnd.Stop },
            new ClipState() { Name = "hover", Length = 20, Preset = StatePreset.Pulse, End = StateEnd.Loop },
            new ClipState() { Name = "press", Length = 8, Preset = StatePreset.FadeOut, End = StateEnd.GoTo, Next = "idle" }
        };
        public ObservableCollection<StateInput> Inputs { get; } = new ObservableCollection<StateInput>()
        {
            new StateInput() { KeyCode = StateClipSpec.GetKeyCode("Space"), FromState = "idle", ToState = "hover" },
            new StateInput() { KeyCode = StateClipSpec.GetKeyCode("Enter"), FromState = "hover", ToState = "press" },
            new StateInput() { KeyCode = StateClipSpec.GetKeyCode("Backspace"), ToState = "idle" }
        };
        public string Status { get; private set; }
        public bool IsIdle => Status == null;

        /// <param name="ownerId">The timeline the clip is placed on, at frame and (x, y).</param>
        public StateClipWindow(IggyDocument document, int ownerId, int frame, float x, float y)
        {
            this.document = document;
            this.ownerId = ownerId;
            this.frame = frame;
            this.x = x;
            this.y = y;
            Arts = document.Records.Values.Where(record => record.Type != RecordType.Font).OrderBy(record => record.CharacterId)
                .Select(record => new KeyValuePair<int, string>(record.CharacterId, $"{record.CharacterId}  {RecordInfo.GetTypeName(record)}  {document.GetExportName(record.CharacterId)}")).ToList();
            ArtId = Arts.FirstOrDefault(art => document.GetRecord(art.Key) is IggyBitmap).Key;
            InitializeComponent();
            DataContext = this;
        }

        private async void Create_Click(object sender, RoutedEventArgs e)
        {
            var spec = new StateClipSpec()
            {
                InstanceName = InstanceName?.Trim(),
                ArtId = ArtId,
                CallbackName = string.IsNullOrWhiteSpace(CallbackName) ? null : CallbackName.Trim(),
                //The grids add a blank row when the user clicks below the last one
                States = States.Where(state => !string.IsNullOrWhiteSpace(state.Name)).ToList(),
                Inputs = Inputs.Where(input => !string.IsNullOrWhiteSpace(input.ToState)).Select(input =>
                    new StateInput() { KeyCode = input.KeyCode, FromState = string.IsNullOrWhiteSpace(input.FromState) ? null : input.FromState, ToState = input.ToState }).ToList()
            };

            if (CodeView.MxmlcPath == null)
            {
                MessagePrompt.Show("mxmlc.exe (Flex SDK) was not found. Pick it with the gear button in the code panel first.", Title, MessagePromptButtons.OK, MessagePromptIcon.Warning);
                return;
            }

            if (!PropertyViewModel.RunEdit(Title, spec.Check))
                return;

            CodeResult result;
            SetBusy("Compiling the class with mxmlc...");

            try
            {
                result = await Task.Run(() => ActionScript.AddStateClipClass(document.Abc, spec, CodeView.MxmlcPath));
            }
            finally
            {
                SetBusy(null);
            }

            if (result.Errors.Count > 0)
            {
                MessagePrompt.Show("The class could not be compiled or added.", Title, MessagePromptButtons.OK, MessagePromptIcon.Error,
                    string.Join(Environment.NewLine, result.Errors.Select(error => error.Line > 0 ? $"line {error.Line}: {error.Message}" : error.Message)));
                return;
            }

            if (PropertyViewModel.RunEdit(Title, () => Edits.AddStateClip(document, ownerId, frame, x, y, spec, result.Abc)))
                DialogResult = true;
        }

        private void SetBusy(string status)
        {
            Status = status;
            NotifyPropertyChanged(nameof(Status));
            NotifyPropertyChanged(nameof(IsIdle));
        }
    }
}
