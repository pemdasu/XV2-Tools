using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using IggyEditor.Model;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.ViewModel
{
    public class TreeNode : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public string Header { get; set; }
        //A second line: the text of an edit text, or the font of a library
        public string Detail { get; set; }
        public List<TreeNode> Children { get; } = new List<TreeNode>();
        public bool IsExpanded { get; set; }
        //What the node shows: the root timeline, a record, a texture, or only properties
        public bool IsRootTimeline { get; set; }
        public int? CharacterId { get; set; }
        public IggyTextureEntry Texture { get; set; }
        public string AbcClass { get; set; }
        //Key of ActionScript.GetMembers
        public string AbcMember { get; set; }
        //Decompiled file of the ABC class ("package/Class.as") and the method index of the member, -1 for a class
        public string File { get; set; }
        public int Method { get; set; } = -1;
        //A place on the timeline of the node's root timeline or sprite (CharacterId)
        public IggyPlace Place { get; set; }

        public bool IsRecord => CharacterId.HasValue && Texture == null && Place == null && !IsRootTimeline;

        private ImageSource thumbnail;
        private bool thumbnailQueued;
        //Set for nodes with a picture. It runs only for rows the tree shows, after the rows are drawn.
        public Func<ImageSource> RenderThumbnail { get; set; }
        public bool HasThumbnail => RenderThumbnail != null;

        public ImageSource Thumbnail
        {
            get
            {
                if (thumbnail == null && RenderThumbnail != null && !thumbnailQueued)
                {
                    thumbnailQueued = true;
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        thumbnail = RenderThumbnail();
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                    }));
                }

                return thumbnail;
            }
        }

        /// <summary>Draw the thumbnail again the next time the row shows, after an edit changed the record.</summary>
        public void ResetThumbnail()
        {
            if (thumbnail == null && !thumbnailQueued)
                return;

            thumbnail = null;
            thumbnailQueued = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }

        //UI Automation names a tree item by its data's text
        public override string ToString() => Header;

        /// <summary>The ABC classes by package, each with its methods. Used by the ABC tab and the code panel.</summary>
        public static List<TreeNode> BuildCodeTree(Abc abc)
        {
            if (abc == null)
                return new List<TreeNode>();

            var names = abc.Instances.ConvertAll(instance => abc.GetMultinameText(instance.Name));

            return Enumerable.Range(0, names.Count)
                .GroupBy(index => names[index].Contains('.') ? names[index].Substring(0, names[index].LastIndexOf('.')) : "(top level)")
                .OrderBy(package => package.Key).Select(package =>
                {
                    var packageNode = new TreeNode() { Header = $"{package.Key} ({package.Count()})" };

                    foreach (int index in package.OrderBy(index => names[index]))
                    {
                        string name = names[index];
                        string file = ActionScript.GetFile(name);
                        var classNode = new TreeNode() { Header = name.Substring(name.LastIndexOf('.') + 1), AbcClass = name, File = file };
                        classNode.Children.AddRange(ActionScript.GetMembers(abc, index).Where(member => member.Value >= 0)
                            .Select(member => new TreeNode() { Header = member.Key, AbcClass = name, AbcMember = member.Key, File = file, Method = member.Value }));
                        packageNode.Children.Add(classNode);
                    }

                    return packageNode;
                }).ToList();
        }
    }
}
