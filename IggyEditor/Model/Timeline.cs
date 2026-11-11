using System.Collections.Generic;
using System.Linq;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Model
{
    /// <summary>An object on a timeline at one frame: the state left by the places at its depth.</summary>
    public class DisplayObject
    {
        public int Depth { get; set; }
        //The movie or imported library that owns the record. Null when a place names an AS3 class that has no export.
        public IggyDocument Document { get; set; }
        public int? CharacterId { get; set; }
        //The place that created the object and the last place that changed it
        public IggyPlace Place { get; set; }
        public IggyPlace LastPlace { get; set; }
        public int StartFrame { get; set; }

        public IggyMatrix Matrix { get; set; } = IggyMatrix.Identity;
        public IggyColorTransform ColorTransform { get; set; }
        public ushort Ratio { get; set; }
        //0 when the object is not a mask
        public ushort ClipDepth { get; set; }
        public string Name { get; set; }
        public byte BlendMode { get; set; } = 1;
    }

    public static class Timeline
    {
        /// <summary>
        /// The frame a clip settles on without AS3: the "wait" label used by DBXV2 menus after their intro, else frame 0.
        /// AS3 frame scripts pick the real frame in game.
        /// </summary>
        public static int GetRestFrame(List<IggyTimelineCommand> commands)
        {
            return IggyTimeline.GetLabels(commands).Where(label => label.Name == "wait").Select(label => label.Frame).FirstOrDefault();
        }

        /// <summary>Run the commands of frames 0 to frame, like the frame player does when it seeks, and return the objects by depth.</summary>
        public static List<DisplayObject> GetDisplayList(IggyDocument document, List<IggyTimelineCommand> commands, int frame)
        {
            var objects = new SortedDictionary<int, DisplayObject>();
            int current = 0;

            foreach (IggyTimelineCommand command in commands)
            {
                switch (command)
                {
                    case IggyShowFrame:
                        if (++current > frame)
                            return objects.Values.ToList();
                        break;
                    case IggyRemove remove:
                        objects.Remove(remove.Depth);
                        break;
                    case IggyPlace place when place.Depth != 0:
                        Place(document, objects, place, current);
                        break;
                }
            }

            return objects.Values.ToList();
        }

        private static void Place(IggyDocument document, SortedDictionary<int, DisplayObject> objects, IggyPlace place, int frame)
        {
            objects.TryGetValue(place.Depth, out DisplayObject old);
            DisplayObject item = old;

            if (place.CreatesObject)
            {
                var placed = document.GetPlacedRecord(place);
                item = new DisplayObject() { Depth = place.Depth, Document = placed?.Document, CharacterId = placed?.CharacterId, Place = place, StartFrame = frame };

                //A replacing place keeps the old matrix, color transform and blend mode when it has none.
                if (old != null && (place.Flags & IggyPlace.FLAG_MOVE) != 0)
                {
                    item.Matrix = old.Matrix;
                    item.ColorTransform = old.ColorTransform;
                    item.BlendMode = old.BlendMode;
                    item.Name = old.Name;
                }

                objects[place.Depth] = item;
            }

            if (item == null)
                return;

            if ((place.Flags & IggyPlace.FLAG_MATRIX) != 0)
                item.Matrix = place.Matrix;
            if ((place.Flags & IggyPlace.FLAG_COLOR_TRANSFORM) != 0)
                item.ColorTransform = place.ColorTransform;
            if ((place.Flags & IggyPlace.FLAG_CLIP_DEPTH) != 0)
                item.ClipDepth = place.ClipDepth;
            if ((place.Flags & IggyPlace.FLAG_NAME) != 0)
                item.Name = place.Name;
            if (place.BlendMode != IggyPlace.BLEND_UNCHANGED)
                item.BlendMode = place.BlendMode;

            item.Ratio = place.Ratio;
            item.LastPlace = place;
        }
    }
}
