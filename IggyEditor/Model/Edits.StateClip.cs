using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.Resource.UndoRedo;

namespace IggyEditor.Model
{
    public enum StatePreset { Hold, FadeIn, FadeOut, Pulse, Blink, SlideIn }

    public enum StateEnd { Stop, Loop, GoTo }

    public class ClipState
    {
        public string Name { get; set; }
        public int Length { get; set; } = 10;
        public StatePreset Preset { get; set; }
        public StateEnd End { get; set; }
        //The state GoTo plays next
        public string Next { get; set; }
    }

    public class StateInput
    {
        public int KeyCode { get; set; }
        //Null: the key works in every state
        public string FromState { get; set; }
        public string ToState { get; set; }
    }

    /// <summary>
    /// A clip whose timeline has one labeled range per state, and an AS3 class that stops or loops at the end of each
    /// state and changes state on game keys or a game callback.
    /// </summary>
    public class StateClipSpec
    {
        public const string PACKAGE = "state_clip";

        //The keys the game sends to Iggy (its key table). Flash key codes are the Windows virtual-key codes.
        public static readonly (string Name, int Code)[] GameKeys =
        {
            ("Up", 38), ("Down", 40), ("Left", 37), ("Right", 39), ("Enter", 13), ("Backspace", 8), ("Escape", 27),
            ("Space", 32), ("X", 88), ("End", 35), ("Insert", 45), ("Page down", 34), ("Delete", 46), ("Page up", 33)
        };

        private static readonly Regex Identifier = new Regex("^[A-Za-z_][A-Za-z0-9_]*$");

        public string InstanceName { get; set; }
        public int ArtId { get; set; }
        //Optional. The game calls it with a state name, through ExternalInterface.
        public string CallbackName { get; set; }
        public List<ClipState> States { get; set; } = new List<ClipState>();
        public List<StateInput> Inputs { get; set; } = new List<StateInput>();

        public string ShortName => $"{InstanceName}_clip";
        public string ClassName => $"{PACKAGE}.{ShortName}";
        public int FrameCount => States.Sum(state => state.Length);

        public int GetStart(string state) => States.TakeWhile(item => item.Name != state).Sum(item => item.Length);

        public static int GetKeyCode(string name) => GameKeys.First(key => key.Name == name).Code;

        public static bool IsGameKey(int code) => GameKeys.Any(key => key.Code == code);

        public void Check()
        {
            if (InstanceName == null || !Identifier.IsMatch(InstanceName))
                throw new InvalidOperationException("The instance name must be a letter or _ followed by letters, digits or _, because AS3 and the class name use it.");
            if (States.Count == 0)
                throw new InvalidOperationException("Add at least one state.");
            if (CallbackName?.Length > 0 && !Identifier.IsMatch(CallbackName))
                throw new InvalidOperationException("The callback name must be an AS3 name.");

            var names = new HashSet<string>();

            foreach (ClipState state in States)
            {
                if (state.Name == null || !Identifier.IsMatch(state.Name) || !names.Add(state.Name))
                    throw new InvalidOperationException($"State \"{state.Name}\": each state needs its own AS3 name, because it becomes a frame label.");
                if (state.Length < 1)
                    throw new InvalidOperationException($"State {state.Name} needs at least one frame.");
            }

            foreach (ClipState state in States.Where(item => item.End == StateEnd.GoTo && !names.Contains(item.Next)))
                throw new InvalidOperationException($"State {state.Name} goes to \"{state.Next}\", which is not a state.");

            foreach (StateInput input in Inputs)
            {
                if (!IsGameKey(input.KeyCode))
                    throw new InvalidOperationException($"Key code {input.KeyCode} is not in the game key table, so the game never sends it.");
                if (!names.Contains(input.ToState) || (input.FromState != null && !names.Contains(input.FromState)))
                    throw new InvalidOperationException("Each input must go from and to states of the clip.");
            }
        }

        /// <summary>
        /// The class source. Frame scripts end the states, as in the stock clips. The key listener is on the stage, because
        /// the game sends its keys there, and it is removed with the clip.
        /// </summary>
        public string ToAs3()
        {
            string name = ShortName;
            var text = new StringBuilder();
            var frameScripts = States.Select(state => (Frame: GetStart(state.Name) + state.Length - 1, State: state)).ToList();

            text.AppendLine($"package {PACKAGE}\n{{\n   import flash.display.MovieClip;\n   import flash.events.Event;\n   import flash.events.KeyboardEvent;\n   import flash.external.ExternalInterface;\n");
            text.AppendLine($"   public dynamic class {name} extends MovieClip\n   {{\n      public function {name}()\n      {{\n         super();");
            text.AppendLine($"         addFrameScript({string.Join(", ", frameScripts.Select(script => $"{script.Frame}, this.frame{script.Frame + 1}"))});");
            text.AppendLine("         addEventListener(Event.ADDED_TO_STAGE, this.onAdded);\n         addEventListener(Event.REMOVED_FROM_STAGE, this.onRemoved);");

            if (CallbackName?.Length > 0)
                text.AppendLine($"         if (ExternalInterface.available)\n            ExternalInterface.addCallback(\"{CallbackName}\", this.setState);");

            text.AppendLine("      }\n");

            foreach (var script in frameScripts)
            {
                string action = script.State.End switch
                {
                    StateEnd.Loop => $"gotoAndPlay(\"{script.State.Name}\");",
                    StateEnd.GoTo => $"gotoAndPlay(\"{script.State.Next}\");",
                    _ => "stop();"
                };
                text.AppendLine($"      internal function frame{script.Frame + 1}():*\n      {{\n         {action}\n      }}\n");
            }

            text.AppendLine("      private function onAdded(event:Event):void\n      {\n         stage.addEventListener(KeyboardEvent.KEY_DOWN, this.onKey);\n      }\n");
            text.AppendLine("      private function onRemoved(event:Event):void\n      {\n         stage.removeEventListener(KeyboardEvent.KEY_DOWN, this.onKey);\n      }\n");
            text.AppendLine("      private function onKey(event:KeyboardEvent):void\n      {\n         switch (event.keyCode)\n         {");

            foreach (var key in Inputs.GroupBy(input => input.KeyCode))
            {
                text.AppendLine($"            case {key.Key}:\n               switch (currentLabel)\n               {{");

                foreach (StateInput input in key.Where(input => input.FromState != null))
                    text.AppendLine($"                  case \"{input.FromState}\":\n                     gotoAndPlay(\"{input.ToState}\");\n                     break;");

                StateInput any = key.FirstOrDefault(input => input.FromState == null);

                if (any != null)
                    text.AppendLine($"                  default:\n                     gotoAndPlay(\"{any.ToState}\");");

                text.AppendLine("               }\n               break;");
            }

            text.AppendLine("         }\n      }\n");
            text.AppendLine("      public function setState(state:String):void\n      {\n         gotoAndPlay(state);\n      }\n   }\n}");
            return text.ToString();
        }

        /// <summary>The clip timeline: the art placed at depth 1, a label at the start of each state, and the keyframes of each preset.</summary>
        public List<IggyTimelineCommand> BuildTimeline()
        {
            var commands = new List<IggyTimelineCommand>()
            {
                IggyFrameLabel.Create(States[0].Name),
                new IggyPlace() { Character = ArtId, Depth = 1, Flags = IggyPlace.FLAG_MATRIX, Matrix = IggyMatrix.Identity }
            };

            foreach (ClipState state in States)
            {
                for (int i = 0; i < state.Length; i++)
                {
                    if (i == 0 && state != States[0])
                        commands.Add(IggyFrameLabel.Create(state.Name));

                    var key = GetPresetKey(state, i);

                    if (key.HasValue)
                    {
                        IggyColorTransform transform = IggyColorTransform.CreateIdentity();
                        transform.SetMultiply(3, (float)key.Value.Alpha);
                        double scale = key.Value.Scale;
                        commands.Add(new IggyPlace()
                        {
                            Depth = 1,
                            Flags = IggyPlace.FLAG_MOVE | IggyPlace.FLAG_MATRIX | IggyPlace.FLAG_COLOR_TRANSFORM,
                            Matrix = new IggyMatrix() { A = (float)scale, D = (float)scale, Tx = (float)key.Value.X },
                            ColorTransform = transform
                        });
                    }

                    commands.Add(new IggyShowFrame());
                }
            }

            return commands;
        }

        //Iggy does not tween, so a moving preset has a keyframe on every frame. Hold has one at its start.
        private static (double Alpha, double Scale, double X)? GetPresetKey(ClipState state, int frame)
        {
            double t = state.Length == 1 ? 1 : frame / (double)(state.Length - 1);

            switch (state.Preset)
            {
                case StatePreset.FadeIn:
                    return (t, 1, 0);
                case StatePreset.FadeOut:
                    return (1 - t, 1, 0);
                case StatePreset.Pulse:
                    return (1, 1 + 0.15 * Math.Sin(Math.PI * t), 0);
                case StatePreset.Blink:
                    return (frame / 4 % 2 == 0 ? 1 : 0.3, 1, 0);
                case StatePreset.SlideIn:
                    return (t, 1, -40 * (1 - t));
                default:
                    return frame == 0 ? (1, 1, 0) : ((double, double, double)?)null;
            }
        }
    }

    public static partial class Edits
    {
        /// <summary>
        /// One undo step: a new sprite with the state timeline, placed at (x, y) on frame of the timeline with the instance
        /// name, the ABC that has its class (see ActionScript.AddStateClipClass), and the export that links the sprite to the class.
        /// </summary>
        public static int AddStateClip(IggyDocument document, int ownerId, int frame, float x, float y, StateClipSpec spec, Abc abc)
        {
            spec.Check();
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);

            if (commands.OfType<IggyPlace>().Any(place => place.Name == spec.InstanceName))
                throw new InvalidOperationException($"This timeline already has an object named {spec.InstanceName}.");
            if (!document.Records.ContainsKey(spec.ArtId))
                throw new InvalidOperationException("The art must be a record of the open movie.");

            var sprite = IggySprite.Create((ushort)document.GetFreeId());
            sprite.Commands = spec.BuildTimeline();
            var undos = new List<IUndoRedo>();
            AddRecord(undos, document, sprite, "State clip");

            IggyPlace place = AddPlacement(document, ownerId, frame, sprite.CharacterId, x, y, undos);
            place.Name = spec.InstanceName;
            place.Flags |= IggyPlace.FLAG_NAME;

            SetAbc(undos, document, abc);
            Insert(undos, document.Exports, document.Exports.Count, (spec.ClassName, (int)sprite.CharacterId));
            Commit(document, undos, "State clip");
            return sprite.CharacterId;
        }
    }
}
