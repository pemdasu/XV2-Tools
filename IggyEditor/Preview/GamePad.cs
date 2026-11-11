using System.Linq;
using IggyEditor.Model;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using XnaGamePad = Microsoft.Xna.Framework.Input.GamePad;

namespace IggyEditor.Preview
{
    /// <summary>
    /// Reads the first controller (MonoGame XInput) and turns button changes into the key codes the game sends to Iggy
    /// (StateClipSpec.GameKeys). Which pad button the game gives each key is not confirmed, so the button mapping below
    /// is the editor's own choice.
    /// </summary>
    public class GamePad
    {
        private static readonly (Buttons Button, Buttons Stick, int Key)[] ButtonKeys = new[]
        {
            (Buttons.DPadUp, Buttons.LeftThumbstickUp, "Up"),
            (Buttons.DPadDown, Buttons.LeftThumbstickDown, "Down"),
            (Buttons.DPadLeft, Buttons.LeftThumbstickLeft, "Left"),
            (Buttons.DPadRight, Buttons.LeftThumbstickRight, "Right"),
            (Buttons.A, Buttons.A, "Enter"),
            (Buttons.B, Buttons.B, "Backspace"),
            (Buttons.X, Buttons.X, "Space"),
            (Buttons.Y, Buttons.Y, "X"),
            (Buttons.LeftShoulder, Buttons.LeftShoulder, "Page up"),
            (Buttons.RightShoulder, Buttons.RightShoulder, "Page down"),
            (Buttons.Start, Buttons.Start, "Escape"),
            (Buttons.Back, Buttons.Back, "Insert"),
            (Buttons.LeftTrigger, Buttons.LeftTrigger, "Delete"),
            (Buttons.RightTrigger, Buttons.RightTrigger, "End"),
        }.Select(entry => (entry.Item1, entry.Item2, StateClipSpec.GetKeyCode(entry.Item3))).ToArray();

        private GamePadState previous;

        public void Poll()
        {
            GamePadState state = XnaGamePad.GetState(PlayerIndex.One);

            foreach (var (button, stick, key) in ButtonKeys)
            {
                bool IsDown(GamePadState pad) => pad.IsButtonDown(button) || pad.IsButtonDown(stick);
                bool down = IsDown(state);

                if (down != IsDown(previous))
                    GamePreview.SendKey(key, down);
            }

            previous = state;
        }
    }
}
