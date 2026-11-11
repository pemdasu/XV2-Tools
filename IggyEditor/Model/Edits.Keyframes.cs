using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.Color;
using Xv2CoreLib.Resource.UndoRedo;

namespace IggyEditor.Model
{
    public enum KeyframeScope { ThisKeyframe, SelectedKeyframes, AllKeyframes }

    /// <summary>Which other keyframes a matrix or color transform edit also changes. The timeline sets it.</summary>
    public class KeyframeSpread
    {
        public KeyframeScope Scope { get; set; }
        //Absolute gives the other keyframes the new value. Relative adds the change, except scale and multiply terms, which are scaled.
        public bool Absolute { get; set; }
        public HashSet<IggyTimelineCommand> Selected { get; set; } = new HashSet<IggyTimelineCommand>();
    }

    /// <summary>Copied places with their frame counted from the first copied frame.</summary>
    public class KeyframeClip
    {
        public List<(int Frame, IggyPlace Place)> Keyframes { get; } = new List<(int Frame, IggyPlace Place)>();
        public int Length { get; set; }
    }

    /// <summary>
    /// Keyframe edits for the timeline panel. A keyframe is a place or remove command, a marker is a frame label.
    /// Edits that move commands between frames rebuild the frame lists and then change only the part of the command list that differs.
    /// </summary>
    public static partial class Edits
    {
        public static KeyframeSpread Spread { get; } = new KeyframeSpread();

        #region Frame lists
        //The commands of each frame without the ShowFrame that ends it. Commands after the last ShowFrame go to tail.
        private static List<List<IggyTimelineCommand>> SplitFrames(List<IggyTimelineCommand> commands, out List<IggyShowFrame> ends, out List<IggyTimelineCommand> tail)
        {
            var frames = new List<List<IggyTimelineCommand>>();
            var current = new List<IggyTimelineCommand>();
            ends = new List<IggyShowFrame>();

            foreach (IggyTimelineCommand command in commands)
            {
                switch (command)
                {
                    case IggyShowFrame end:
                        ends.Add(end);
                        frames.Add(current);
                        current = new List<IggyTimelineCommand>();
                        break;
                    default:
                        current.Add(command);
                        break;
                }
            }

            tail = current;
            return frames;
        }

        //ends gives the ShowFrame of each frame, so unchanged frames keep their command objects. Missing ones are new.
        private static void ReplaceFrames(IggyDocument document, int ownerId, List<List<IggyTimelineCommand>> frames, List<IggyShowFrame> ends, List<IggyTimelineCommand> tail, List<IUndoRedo> undos)
        {
            var wanted = new List<IggyTimelineCommand>();

            for (int i = 0; i < frames.Count; i++)
            {
                wanted.AddRange(frames[i]);
                wanted.Add(i < ends.Count ? ends[i] : new IggyShowFrame());
            }

            wanted.AddRange(tail);
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            int start = 0, end = 0;

            while (start < commands.Count && start < wanted.Count && commands[start] == wanted[start])
                start++;

            while (end < commands.Count - start && end < wanted.Count - start && commands[commands.Count - 1 - end] == wanted[wanted.Count - 1 - end])
                end++;

            for (int i = commands.Count - 1 - end; i >= start; i--)
                Remove(undos, commands, commands[i]);

            for (int i = start; i < wanted.Count - end; i++)
                Insert(undos, commands, i, wanted[i]);
        }

        private static Dictionary<IggyTimelineCommand, int> GetFrames(List<IggyTimelineCommand> commands)
        {
            var result = new Dictionary<IggyTimelineCommand, int>();
            int frame = 0;

            foreach (IggyTimelineCommand command in commands)
            {
                if (command is IggyShowFrame)
                    frame++;
                else
                    result[command] = frame;
            }

            return result;
        }

        //The commands of the object a place or remove belongs to: its place, moves and remove
        private static List<IggyTimelineCommand> FindObjectCommands(List<IggyTimelineCommand> commands, IggyTimelineCommand keyframe)
        {
            int depth = IggyTimeline.GetDepth(keyframe);

            for (int i = commands.IndexOf(keyframe); i >= 0; i--)
            {
                if (commands[i] is IggyPlace place && place.Depth == depth && place.CreatesObject)
                    return GetObjectCommands(commands, place);
            }

            return new List<IggyTimelineCommand>() { keyframe };
        }

        private static void CheckFrame(List<IggyTimelineCommand> commands, int frame)
        {
            if (frame < 0 || frame >= IggyTimeline.GetFrameCount(commands))
                throw new InvalidOperationException($"Frame {frame + 1} is not on this timeline, which has {IggyTimeline.GetFrameCount(commands)} frames.");
        }
        #endregion

        #region Keyframes
        public static List<IggyPlace> GetObjectKeyframes(IggyDocument document, int ownerId, IggyPlace place) => GetObjectCommands(document.GetTimeline(ownerId), place).OfType<IggyPlace>().ToList();

        /// <summary>
        /// Move places and removes by delta frames. Each object row keeps the order of its commands, so a keyframe cannot pass
        /// another keyframe of its depth.
        /// </summary>
        public static void MoveKeyframes(IggyDocument document, int ownerId, IEnumerable<IggyTimelineCommand> keyframes, int delta)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var moved = keyframes.Where(command => command is IggyPlace || command is IggyRemove).Distinct().ToList();

            if (delta == 0 || moved.Count == 0)
                return;

            var frames = SplitFrames(commands, out var ends, out var tail);
            var frameOf = GetFrames(commands);
            var order = commands.Select((command, index) => (command, index)).ToDictionary(pair => pair.command, pair => pair.index);

            foreach (IggyTimelineCommand command in moved)
            {
                int target = frameOf[command] + delta;

                if (target < 0 || target >= frames.Count)
                    throw new InvalidOperationException("Keyframes cannot move before the first frame or after the last frame.");

                frames[frameOf[command]].Remove(command);
            }

            foreach (IggyTimelineCommand command in moved.OrderBy(command => order[command]))
            {
                List<IggyTimelineCommand> target = frames[frameOf[command] + delta];
                int depth = IggyTimeline.GetDepth(command);
                int index = target.FindIndex(other => !(other is IggyFrameLabel) && IggyTimeline.GetDepth(other) == depth && order[other] > order[command]);
                target.Insert(index < 0 ? target.Count : index, command);
            }

            var oldRows = commands.Where(command => command is IggyPlace || command is IggyRemove).ToLookup(IggyTimeline.GetDepth);
            var newRows = frames.SelectMany(frame => frame).Where(command => command is IggyPlace || command is IggyRemove).ToLookup(IggyTimeline.GetDepth);

            foreach (var row in oldRows)
            {
                if (!row.SequenceEqual(newRows[row.Key]))
                    throw new InvalidOperationException($"A keyframe cannot pass another keyframe of its row (depth {row.Key}).");
            }

            var undos = new List<IUndoRedo>();
            ReplaceFrames(document, ownerId, frames, ends, tail, undos);
            Commit(document, undos, "Move keyframes");
        }

        /// <summary>
        /// Delete places and removes. Deleting the place that creates an object deletes the object: its moves and its remove too.
        /// A remove followed by a new object at its depth stays, because the new object needs the depth free.
        /// </summary>
        public static void DeleteKeyframes(IggyDocument document, int ownerId, IEnumerable<IggyTimelineCommand> keyframes)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var deleted = new HashSet<IggyTimelineCommand>();

            foreach (IggyTimelineCommand command in keyframes.Where(commands.Contains))
            {
                switch (command)
                {
                    case IggyPlace place when place.CreatesObject:
                        deleted.UnionWith(GetObjectCommands(commands, place));
                        break;
                    case IggyPlace place:
                        deleted.Add(place);
                        break;
                    case IggyRemove remove:
                        IggyPlace next = commands.Skip(commands.IndexOf(remove) + 1).OfType<IggyPlace>().FirstOrDefault(place => place.Depth == remove.Depth);

                        if (next != null && next.CreatesObject)
                            throw new InvalidOperationException($"The remove at depth {remove.Depth} frees the depth for the next object there. Delete or move that object first.");

                        deleted.Add(remove);
                        break;
                }
            }

            if (deleted.Count == 0)
                return;

            var undos = new List<IUndoRedo>();

            foreach (IggyTimelineCommand command in commands.Where(deleted.Contains).Reverse().ToList())
                Remove(undos, commands, command);

            Commit(document, undos, "Delete keyframes");
        }

        public static KeyframeClip CopyKeyframes(IggyDocument document, int ownerId, IEnumerable<IggyTimelineCommand> keyframes)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var frameOf = GetFrames(commands);
            var places = commands.OfType<IggyPlace>().Where(keyframes.Contains).ToList();
            return places.Count == 0 ? new KeyframeClip() : CopyPlaces(places, frameOf, places.Min(place => frameOf[place]), places.Max(place => frameOf[place]));
        }

        /// <summary>The places of every object row in frames first to last.</summary>
        public static KeyframeClip CopyKeyframeRange(IggyDocument document, int ownerId, int first, int last)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, first);
            CheckFrame(commands, last);
            var frameOf = GetFrames(commands);
            var places = commands.OfType<IggyPlace>().Where(place => place.Depth != 0 && frameOf[place] >= first && frameOf[place] <= last).ToList();
            return CopyPlaces(places, frameOf, first, last);
        }

        private static KeyframeClip CopyPlaces(List<IggyPlace> places, Dictionary<IggyTimelineCommand, int> frameOf, int first, int last)
        {
            var clip = new KeyframeClip() { Length = last - first + 1 };
            clip.Keyframes.AddRange(places.Select(place => (frameOf[place] - first, place.Clone())));
            return clip;
        }

        /// <summary>
        /// Paste copied places from frame on. A pasted keyframe on a frame that has a keyframe of its row gives that keyframe its
        /// matrix, color transform, morph ratio and blend mode. On an object without a keyframe there it becomes a move. A copied
        /// object place on an empty row places the object again. depth pastes every keyframe on that row. Returns the number of
        /// keyframes that had no object to go to.
        /// </summary>
        public static int PasteKeyframes(IggyDocument document, int ownerId, KeyframeClip clip, int frame, int? depth)
        {
            var undos = new List<IUndoRedo>();
            int skipped = PasteKeyframes(document, ownerId, clip, frame, depth, undos);
            Commit(document, undos, "Paste keyframes");
            return skipped;
        }

        /// <summary>Insert as many frames as the clip has after frame, then paste the clip there.</summary>
        public static int PasteKeyframeRange(IggyDocument document, int ownerId, KeyframeClip clip, int frame)
        {
            var undos = new List<IUndoRedo>();
            InsertFrames(document, ownerId, frame, Math.Max(1, clip.Length), undos);
            int skipped = PasteKeyframes(document, ownerId, clip, frame + 1, null, undos);
            Commit(document, undos, "Paste keyframe range");
            return skipped;
        }

        private static int PasteKeyframes(IggyDocument document, int ownerId, KeyframeClip clip, int frame, int? depth, List<IUndoRedo> undos)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, frame);
            var frames = SplitFrames(commands, out var ends, out var tail);
            int skipped = 0;

            foreach (var keyframe in clip.Keyframes)
            {
                int target = frame + keyframe.Frame;
                ushort row = (ushort)(depth ?? keyframe.Place.Depth);

                if (target >= frames.Count || row == 0)
                {
                    skipped++;
                    continue;
                }

                IggyPlace existing = frames[target].OfType<IggyPlace>().LastOrDefault(place => place.Depth == row);

                if (existing != null)
                {
                    CopyValues(undos, keyframe.Place, existing);
                }
                else if (GetObjectAt(frames, row, target) != null)
                {
                    IggyPlace move = CreateMove(row);
                    CopyValues(new List<IUndoRedo>(), keyframe.Place, move);
                    frames[target].Add(move);
                }
                else if (keyframe.Place.CreatesObject)
                {
                    IggyPlace place = keyframe.Place.Clone();
                    place.Depth = row;
                    place.Flags &= unchecked((byte)~IggyPlace.FLAG_MOVE);
                    frames[target].Add(place);
                    FreeDepthBeforeNextObject(frames, row, target);
                }
                else
                {
                    skipped++;
                }
            }

            ReplaceFrames(document, ownerId, frames, ends, tail, undos);
            return skipped;
        }

        //The place that created the object at depth after the commands of frame ran, or null
        private static IggyPlace GetObjectAt(List<List<IggyTimelineCommand>> frames, int depth, int frame)
        {
            IggyPlace current = null;

            for (int i = 0; i <= frame; i++)
            {
                foreach (IggyTimelineCommand command in frames[i])
                {
                    switch (command)
                    {
                        case IggyPlace place when place.Depth == depth && place.CreatesObject:
                            current = place;
                            break;
                        case IggyRemove remove when remove.Depth == depth:
                            current = null;
                            break;
                    }
                }
            }

            return current;
        }

        //A pasted object on a row that gets another object later must be removed before that object, as the exporter does
        private static void FreeDepthBeforeNextObject(List<List<IggyTimelineCommand>> frames, ushort depth, int frame)
        {
            for (int i = frame + 1; i < frames.Count; i++)
            {
                int index = frames[i].FindIndex(command => IggyTimeline.GetDepth(command) == depth && !(command is IggyFrameLabel));

                if (index < 0)
                    continue;

                if (frames[i][index] is IggyPlace next && next.CreatesObject && (next.Flags & IggyPlace.FLAG_MOVE) == 0)
                    frames[i].Insert(index, IggyRemove.Create(depth));

                return;
            }
        }

        private static IggyPlace CreateMove(ushort depth) => new IggyPlace() { Depth = depth, Flags = IggyPlace.FLAG_MOVE };

        private static void CopyValues(List<IUndoRedo> undos, IggyPlace from, IggyPlace to)
        {
            byte flags = to.Flags;

            if ((from.Flags & IggyPlace.FLAG_MATRIX) != 0)
            {
                Set(undos, to, nameof(IggyPlace.Matrix), from.Matrix);
                flags |= IggyPlace.FLAG_MATRIX;
            }

            if ((from.Flags & IggyPlace.FLAG_COLOR_TRANSFORM) != 0)
            {
                Set(undos, to, nameof(IggyPlace.ColorTransform), from.ColorTransform.Clone());
                flags |= IggyPlace.FLAG_COLOR_TRANSFORM;
            }

            Set(undos, to, nameof(IggyPlace.Ratio), from.Ratio);

            if (from.BlendMode != IggyPlace.BLEND_UNCHANGED)
                Set(undos, to, nameof(IggyPlace.BlendMode), from.BlendMode);

            if (flags != to.Flags)
                Set(undos, to, nameof(IggyPlace.Flags), flags);
        }
        #endregion

        #region Frames
        public static void InsertFrames(IggyDocument document, int ownerId, int afterFrame, int count)
        {
            var undos = new List<IUndoRedo>();
            InsertFrames(document, ownerId, afterFrame, count, undos);
            Commit(document, undos, count == 1 ? "Insert frame" : "Insert frames");
        }

        private static void InsertFrames(IggyDocument document, int ownerId, int afterFrame, int count, List<IUndoRedo> undos)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, afterFrame);

            if (count < 1)
                throw new InvalidOperationException("Insert at least one frame.");

            var frames = SplitFrames(commands, out var ends, out var tail);

            for (int i = 0; i < count; i++)
            {
                frames.Insert(afterFrame + 1, new List<IggyTimelineCommand>());
                ends.Insert(afterFrame + 1, new IggyShowFrame());
            }

            ReplaceFrames(document, ownerId, frames, ends, tail, undos);
        }

        /// <summary>
        /// Remove frames first to first + count - 1. Their places, removes and labels run on the next frame (on the frame before for
        /// the last frames), so later frames show the same state. AS3 frame numbers after the range change.
        /// </summary>
        public static void RemoveFrames(IggyDocument document, int ownerId, int first, int count)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var frames = SplitFrames(commands, out var ends, out var tail);
            CheckFrame(commands, first);
            count = Math.Min(count, frames.Count - first);

            if (count >= frames.Count)
                throw new InvalidOperationException("A timeline needs at least one frame.");

            var merged = frames.GetRange(first, count).SelectMany(frame => frame).ToList();

            if (first + count < frames.Count)
                frames[first + count].InsertRange(0, merged);
            else
                frames[first - 1].AddRange(merged);

            frames.RemoveRange(first, count);
            ends.RemoveRange(first, count);
            var undos = new List<IUndoRedo>();
            ReplaceFrames(document, ownerId, frames, ends, tail, undos);
            Commit(document, undos, count == 1 ? "Remove frame" : "Remove frames");
        }

        /// <summary>Add empty frames at the end. Objects on the last frame stay on the new frames.</summary>
        public static void ExtendAnimation(IggyDocument document, int ownerId, int frameCount)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            int count = IggyTimeline.GetFrameCount(commands);

            if (frameCount <= count)
                throw new InvalidOperationException($"The timeline already has {count} frames. Use Remove keyframe range to make it shorter.");

            var undos = new List<IUndoRedo>();
            InsertFrames(document, ownerId, count - 1, frameCount - count, undos);
            Commit(document, undos, "Extend animation");
        }

        /// <summary>
        /// Stretch or squeeze frames first to last to length frames. Each frame moves to the same point in the new range, frames
        /// after the range move with its end. Frames that land on one frame run their commands there in their old order.
        /// </summary>
        public static void RescaleAnimation(IggyDocument document, int ownerId, int first, int last, int length)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, first);
            CheckFrame(commands, last);

            if (last < first || length < 1)
                throw new InvalidOperationException("The range must end after it starts and the new length must be at least one frame.");

            var frames = SplitFrames(commands, out var ends, out var tail);
            int oldLength = last - first + 1;
            var result = frames.Take(first).ToList();

            for (int i = 0; i < length; i++)
                result.Add(new List<IggyTimelineCommand>());

            for (int frame = first; frame <= last; frame++)
            {
                int target = oldLength == 1 ? 0 : (int)Math.Round((frame - first) * (length - 1) / (double)(oldLength - 1));
                result[first + target].AddRange(frames[frame]);
            }

            result.AddRange(frames.Skip(last + 1));
            var undos = new List<IUndoRedo>();
            ReplaceFrames(document, ownerId, result, ends.Take(result.Count).ToList(), tail, undos);
            Commit(document, undos, "Rescale animation");
        }

        /// <summary>
        /// Play frames first to last backwards: frame first + last - f shows what frame f showed. The range is rebuilt from the
        /// shown state of each frame, so an object that starts in the range ends there instead. Labels stay on their frames.
        /// The frame after the range gets the commands that bring back the state it had before.
        /// </summary>
        public static void ReverseAnimation(IggyDocument document, int ownerId, int first, int last)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, first);
            CheckFrame(commands, last);

            if (last <= first)
                throw new InvalidOperationException("Reverse needs a range of at least two frames.");

            var states = new Dictionary<int, Dictionary<int, DisplayObject>>();

            for (int frame = first - 1; frame <= last; frame++)
                states[frame] = frame < 0 ? new Dictionary<int, DisplayObject>() : Timeline.GetDisplayList(document, commands, frame).ToDictionary(item => item.Depth);

            var frames = SplitFrames(commands, out var ends, out var tail);

            for (int frame = first; frame <= last; frame++)
            {
                var previous = frame == first ? states[first - 1] : states[first + last - frame + 1];
                var kept = frames[frame].Where(command => command is IggyFrameLabel || (command is IggyPlace place && place.Depth == 0)).ToList();
                kept.AddRange(GetTransition(previous, states[first + last - frame]));
                frames[frame] = kept;
            }

            if (last + 1 < frames.Count)
                frames[last + 1].InsertRange(0, GetTransition(states[first], states[last]));

            var undos = new List<IUndoRedo>();
            ReplaceFrames(document, ownerId, frames, ends, tail, undos);
            Commit(document, undos, "Reverse animation");
        }

        //Commands that turn the shown state from into to
        private static List<IggyTimelineCommand> GetTransition(Dictionary<int, DisplayObject> from, Dictionary<int, DisplayObject> to)
        {
            var result = new List<IggyTimelineCommand>();

            foreach (int depth in from.Keys.Union(to.Keys).OrderBy(depth => depth))
            {
                from.TryGetValue(depth, out DisplayObject old);
                to.TryGetValue(depth, out DisplayObject item);

                if (item != null && old != null && old.Place == item.Place)
                {
                    IggyPlace move = GetMove(old, item);

                    if (move != null)
                        result.Add(move);

                    continue;
                }

                if (old != null)
                    result.Add(IggyRemove.Create((ushort)depth));

                if (item != null)
                    result.Add(CreatePlace(item));
            }

            return result;
        }

        private static IggyPlace GetMove(DisplayObject old, DisplayObject item)
        {
            IggyPlace move = CreateMove((ushort)item.Depth);
            bool changed = old.Ratio != item.Ratio;
            move.Ratio = item.Ratio;

            if (!old.Matrix.Equals(item.Matrix))
            {
                move.Flags |= IggyPlace.FLAG_MATRIX;
                move.Matrix = item.Matrix;
                changed = true;
            }

            if (!SameColorTransform(old.ColorTransform, item.ColorTransform))
            {
                move.Flags |= IggyPlace.FLAG_COLOR_TRANSFORM;
                move.ColorTransform = item.ColorTransform?.Clone() ?? IggyColorTransform.CreateIdentity();
                changed = true;
            }

            if (old.BlendMode != item.BlendMode)
            {
                move.BlendMode = item.BlendMode;
                changed = true;
            }

            if (old.ClipDepth != item.ClipDepth)
            {
                move.Flags |= IggyPlace.FLAG_CLIP_DEPTH;
                move.ClipDepth = item.ClipDepth;
                changed = true;
            }

            //A move cannot clear an instance name, only set one
            if (item.Name != null && old.Name != item.Name)
            {
                move.Flags |= IggyPlace.FLAG_NAME;
                move.Name = item.Name;
                changed = true;
            }

            return changed ? move : null;
        }

        //The place that created item, with the state item has
        private static IggyPlace CreatePlace(DisplayObject item)
        {
            IggyPlace place = item.Place.Clone();
            byte flags = (byte)(place.Flags & ~(IggyPlace.FLAG_MOVE | IggyPlace.FLAG_COLOR_TRANSFORM | IggyPlace.FLAG_NAME | IggyPlace.FLAG_CLIP_DEPTH));
            place.Matrix = item.Matrix;
            flags |= IggyPlace.FLAG_MATRIX;
            place.ColorTransform = item.ColorTransform?.Clone();
            place.Name = item.Name;
            place.ClipDepth = item.ClipDepth;
            place.Ratio = item.Ratio;
            place.BlendMode = item.BlendMode;

            if (place.ColorTransform != null)
                flags |= IggyPlace.FLAG_COLOR_TRANSFORM;
            if (place.Name != null)
                flags |= IggyPlace.FLAG_NAME;
            if (place.ClipDepth != 0)
                flags |= IggyPlace.FLAG_CLIP_DEPTH;

            place.Flags = flags;
            return place;
        }

        private static bool SameColorTransform(IggyColorTransform a, IggyColorTransform b)
        {
            return a == b || (a != null && b != null && a.Raw.SequenceEqual(b.Raw));
        }
        #endregion

        #region Markers
        public static IggyFrameLabel AddLabel(IggyDocument document, int ownerId, int frame, string name)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, frame);
            name = CheckLabelName(commands, name, null);
            IggyFrameLabel label = IggyFrameLabel.Create(name);
            var undos = new List<IUndoRedo>();
            Insert(undos, commands, GetFrameStart(commands, frame), label);
            Commit(document, undos, "Add marker");
            return label;
        }

        public static void RenameLabel(IggyDocument document, int ownerId, IggyFrameLabel label, string name)
        {
            name = CheckLabelName(document.GetTimeline(ownerId), name, label);
            var undos = new List<IUndoRedo>();
            Set(undos, label, nameof(IggyFrameLabel.Name), name);
            Commit(document, undos, "Rename marker");
        }

        public static void MoveLabel(IggyDocument document, int ownerId, IggyFrameLabel label, int frame)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            CheckFrame(commands, frame);
            var undos = new List<IUndoRedo>();
            Remove(undos, commands, label);
            Insert(undos, commands, GetFrameStart(commands, frame), label);
            Commit(document, undos, "Move marker");
        }

        public static void RemoveLabel(IggyDocument document, int ownerId, IggyFrameLabel label)
        {
            var undos = new List<IUndoRedo>();
            Remove(undos, document.GetTimeline(ownerId), label);
            Commit(document, undos, "Delete marker");
        }

        //AS3 calls gotoAndPlay with the label name, so two labels with one name would make the second one unreachable
        private static string CheckLabelName(List<IggyTimelineCommand> commands, string name, IggyFrameLabel label)
        {
            name = name?.Trim();

            if (string.IsNullOrEmpty(name))
                throw new InvalidOperationException("A marker needs a name.");

            if (commands.OfType<IggyFrameLabel>().Any(other => other != label && other.Name == name))
                throw new InvalidOperationException($"This timeline already has a marker named \"{name}\".");

            return name;
        }

        private static int GetFrameStart(List<IggyTimelineCommand> commands, int frame) => frame == 0 ? 0 : GetFrameEnd(commands, frame - 1) + 1;
        #endregion

        #region Values across keyframes
        private static List<IggyPlace> GetSpreadTargets(IggyDocument document, int ownerId, DisplayObject item)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);

            switch (Spread.Scope)
            {
                case KeyframeScope.SelectedKeyframes:
                    return commands.OfType<IggyPlace>().Where(place => place != item.LastPlace && Spread.Selected.Contains(place)).ToList();
                case KeyframeScope.AllKeyframes:
                    return GetObjectCommands(commands, item.Place).OfType<IggyPlace>().Where(place => place != item.LastPlace).ToList();
                default:
                    return new List<IggyPlace>();
            }
        }

        //The keyframe whose matrix or color transform a keyframe shows: itself, else the last earlier keyframe of its object that sets one
        private static IggyPlace GetSettingKeyframe(List<IggyTimelineCommand> commands, IggyPlace place, byte flag)
        {
            var objectCommands = FindObjectCommands(commands, place);
            return objectCommands.Take(objectCommands.IndexOf(place) + 1).OfType<IggyPlace>().LastOrDefault(earlier => (earlier.Flags & flag) != 0);
        }

        private static double SpreadValue(double old, double now, double value, bool scale)
        {
            if (Math.Abs(now - old) < 1e-6)
                return value;
            if (Spread.Absolute)
                return now;

            return scale && Math.Abs(old) > 1e-9 ? value * now / old : value + now - old;
        }

        /// <summary>
        /// The parts of the matrix that the edit of item changed are changed on the Spread keyframes too. With only the
        /// position changed, the other keyframes keep their matrix and only move.
        /// </summary>
        private static void SpreadMatrix(IggyDocument document, int ownerId, DisplayObject item, IggyMatrix matrix, List<IUndoRedo> undos)
        {
            List<IggyPlace> targets = GetSpreadTargets(document, ownerId, item);

            if (Spread.Scope == KeyframeScope.AllKeyframes)
                targets = targets.Where(place => place.CreatesObject || (place.Flags & IggyPlace.FLAG_MATRIX) != 0).ToList();

            if (targets.Count == 0)
                return;

            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            MatrixParts old = MatrixParts.From(item.Matrix), now = MatrixParts.From(matrix);
            bool onlyPosition = Math.Abs(old.ScaleX - now.ScaleX) < 1e-6 && Math.Abs(old.ScaleY - now.ScaleY) < 1e-6 &&
                                Math.Abs(old.Rotation - now.Rotation) < 1e-6 && Math.Abs(old.Skew - now.Skew) < 1e-6;
            var values = targets.Select(place => GetSettingKeyframe(commands, place, IggyPlace.FLAG_MATRIX)?.Matrix ?? IggyMatrix.Identity).ToList();

            for (int i = 0; i < targets.Count; i++)
            {
                IggyMatrix value = values[i];

                if (onlyPosition)
                {
                    value.Tx = (float)SpreadValue(old.X, now.X, value.Tx, false);
                    value.Ty = (float)SpreadValue(old.Y, now.Y, value.Ty, false);
                }
                else
                {
                    MatrixParts parts = MatrixParts.From(value);
                    parts.X = SpreadValue(old.X, now.X, parts.X, false);
                    parts.Y = SpreadValue(old.Y, now.Y, parts.Y, false);
                    parts.ScaleX = SpreadValue(old.ScaleX, now.ScaleX, parts.ScaleX, true);
                    parts.ScaleY = SpreadValue(old.ScaleY, now.ScaleY, parts.ScaleY, true);
                    parts.Rotation = SpreadValue(old.Rotation, now.Rotation, parts.Rotation, false);
                    parts.Skew = SpreadValue(old.Skew, now.Skew, parts.Skew, false);
                    value = parts.ToMatrix();
                }

                SetFlag(undos, targets[i], IggyPlace.FLAG_MATRIX, true);
                Set(undos, targets[i], nameof(IggyPlace.Matrix), value);
            }
        }

        private static float GetMultiply(IggyColorTransform transform, int channel) => transform == null || !transform.HasMultiply ? 1 : transform.GetMultiply(channel);

        private static short GetAdd(IggyColorTransform transform, int channel) => transform == null || !transform.HasAdd ? (short)0 : transform.GetAdd(channel);

        private static void SpreadColorTransform(IggyDocument document, int ownerId, DisplayObject item, IggyColorTransform transform, List<IUndoRedo> undos)
        {
            List<IggyPlace> targets = GetSpreadTargets(document, ownerId, item);

            if (Spread.Scope == KeyframeScope.AllKeyframes)
                targets = targets.Where(place => place.CreatesObject || (place.Flags & IggyPlace.FLAG_COLOR_TRANSFORM) != 0).ToList();

            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var values = targets.Select(place => GetSettingKeyframe(commands, place, IggyPlace.FLAG_COLOR_TRANSFORM)?.ColorTransform).ToList();

            for (int i = 0; i < targets.Count; i++)
            {
                IggyColorTransform edited = values[i]?.Clone() ?? IggyColorTransform.CreateIdentity();

                for (int channel = 0; channel < 4; channel++)
                {
                    edited.SetMultiply(channel, (float)SpreadValue(GetMultiply(item.ColorTransform, channel), GetMultiply(transform, channel), GetMultiply(values[i], channel), true));
                    double add = SpreadValue(GetAdd(item.ColorTransform, channel), GetAdd(transform, channel), GetAdd(values[i], channel), false);
                    edited.SetAdd(channel, (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(add))));
                }

                edited.UseAllTerms();
                Set(undos, targets[i], nameof(IggyPlace.ColorTransform), edited);
                SetFlag(undos, targets[i], IggyPlace.FLAG_COLOR_TRANSFORM, true);
            }
        }

        /// <summary>The color transforms of keyframes for the EEPK Organiser hue window (RecolorAll). A keyframe without its own color transform starts from the one it shows.</summary>
        public static IHueAdjustment GetKeyframeColors(IggyDocument document, int ownerId, IEnumerable<IggyPlace> keyframes)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var onTimeline = new HashSet<IggyTimelineCommand>(commands);
            var targets = keyframes.Where(onTimeline.Contains).Distinct().ToList();

            if (targets.Count == 0)
                throw new InvalidOperationException("Select keyframes first.");

            return new KeyframeColors()
            {
                Document = document,
                OwnerId = ownerId,
                Keyframes = targets.ConvertAll(place => (place, GetSettingKeyframe(commands, place, IggyPlace.FLAG_COLOR_TRANSFORM)?.ColorTransform))
            };
        }

        /// <summary>The solid fill and line colors of a shape (and the end colors of a morph shape). Gradients and bitmaps keep theirs.</summary>
        public static IHueAdjustment GetShapeColors(IggyDocument document, IggyShape shape)
        {
            if (!document.Records.ContainsValue(shape))
                throw new InvalidOperationException("Only shapes of the open movie can be edited, not shapes of an imported library.");

            var styles = shape.SubShapes.Concat(shape.EndSubShapes ?? new List<IggySubShape>())
                .SelectMany(sub => (sub.Fills ?? new List<IggyFillStyle>()).Concat(sub.Lines ?? new List<IggyLineStyle>()))
                .Where(style => style.Type == IggyFillType.Solid).Distinct().ToList();

            if (styles.Count == 0)
                throw new InvalidOperationException("The shape has no solid fills or lines.");

            return new ShapeColors() { Document = document, Shape = shape, Styles = styles };
        }

        //Gray, white and black have no hue, so the EEPK Organiser tools leave them as they are
        private static Xv2Color? WithHue(Xv2Color color) => color.IsSameChannels ? (Xv2Color?)null : color;

        private static Xv2Color ApplyHue(Xv2Color color, HueAdjustmentInput input)
        {
            return input.HueSet ? color.ApplyHueSet((int)input.Hue, input.Variance) : color.ApplyHueAdjustment((int)input.Hue, (float)input.Saturation, (float)input.Lightness);
        }

        private static Xv2Color? GetMultiplyColor(IggyColorTransform transform) => WithHue(new Xv2Color(GetMultiply(transform, 0), GetMultiply(transform, 1), GetMultiply(transform, 2)));

        //Negative add terms darken, and hue has no meaning for them
        private static Xv2Color? GetAddColor(IggyColorTransform transform)
        {
            short red = GetAdd(transform, 0), green = GetAdd(transform, 1), blue = GetAdd(transform, 2);
            return red < 0 || green < 0 || blue < 0 ? null : WithHue(new Xv2Color(red / 255f, green / 255f, blue / 255f));
        }

        private class KeyframeColors : IHueAdjustment
        {
            public IggyDocument Document;
            public int OwnerId;
            //Each keyframe with the color transform it shows before the change
            public List<(IggyPlace Place, IggyColorTransform Shown)> Keyframes;

            public void AccumulateUsedColors(Xv2ColorAccumulator accumulator)
            {
                foreach (var keyframe in Keyframes)
                {
                    Xv2Color? multiply = GetMultiplyColor(keyframe.Shown), add = GetAddColor(keyframe.Shown);

                    if (multiply.HasValue)
                        accumulator.AddColor(multiply.Value);
                    if (add.HasValue)
                        accumulator.AddColor(add.Value);
                }
            }

            public Task ApplyHueAdjustment(HueAdjustmentInput input)
            {
                foreach (var keyframe in Keyframes)
                {
                    Xv2Color? multiply = GetMultiplyColor(keyframe.Shown), add = GetAddColor(keyframe.Shown);

                    if (!multiply.HasValue && !add.HasValue)
                        continue;

                    IggyColorTransform edited = keyframe.Shown?.Clone() ?? IggyColorTransform.CreateIdentity();

                    if (multiply.HasValue)
                    {
                        Xv2Color changed = ApplyHue(multiply.Value, input);
                        edited.SetMultiply(0, changed.R);
                        edited.SetMultiply(1, changed.G);
                        edited.SetMultiply(2, changed.B);
                    }

                    if (add.HasValue)
                    {
                        Xv2Color changed = ApplyHue(add.Value, input);
                        edited.SetAdd(0, (short)Math.Round(changed.R * 255));
                        edited.SetAdd(1, (short)Math.Round(changed.G * 255));
                        edited.SetAdd(2, (short)Math.Round(changed.B * 255));
                    }

                    edited.UseAllTerms();
                    Set(input.Undos, keyframe.Place, nameof(IggyPlace.ColorTransform), edited);
                    SetFlag(input.Undos, keyframe.Place, IggyPlace.FLAG_COLOR_TRANSFORM, true);
                }

                //The window applies only on OK, so Cancel leaves the movie unchanged
                Document.RaiseChanged();
                return Task.CompletedTask;
            }
        }

        private class ShapeColors : IHueAdjustment
        {
            public IggyDocument Document;
            public IggyShape Shape;
            public List<IggyFillStyle> Styles;

            private static Xv2Color? ToColor(uint rgba) => WithHue(new Xv2Color((byte)rgba, (byte)(rgba >> 8), (byte)(rgba >> 16)));

            private static uint ToRgba(Xv2Color color, uint rgba) => (rgba & 0xFF000000) | color.R_Byte | (uint)color.G_Byte << 8 | (uint)color.B_Byte << 16;

            public void AccumulateUsedColors(Xv2ColorAccumulator accumulator)
            {
                var colors = Styles.SelectMany(style => Shape.Type == RecordType.MorphShape ? new[] { style.ColorRgba, style.EndColorRgba } : new[] { style.ColorRgba });

                foreach (Xv2Color? color in colors.Select(ToColor).Where(color => color.HasValue))
                    accumulator.AddColor(color.Value);
            }

            public Task ApplyHueAdjustment(HueAdjustmentInput input)
            {
                foreach (IggyFillStyle style in Styles)
                {
                    if (ToColor(style.ColorRgba) is Xv2Color color)
                        Set(input.Undos, style, nameof(IggyFillStyle.ColorRgba), ToRgba(ApplyHue(color, input), style.ColorRgba));

                    if (Shape.Type == RecordType.MorphShape && ToColor(style.EndColorRgba) is Xv2Color endColor)
                        Set(input.Undos, style, nameof(IggyFillStyle.EndColorRgba), ToRgba(ApplyHue(endColor, input), style.EndColorRgba));
                }

                Document.RaiseChanged();
                return Task.CompletedTask;
            }
        }
        #endregion
    }
}
