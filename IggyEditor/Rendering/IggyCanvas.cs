using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoGame.Framework.WpfInterop;
using IggyEditor.Model;
using Pfim;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.Rendering
{
    public class IggyCanvas : WpfGame
    {
        //SWF gradients are defined on a square from -819.2 to 819.2 pixels
        private const float GRADIENT_HALF = 819.2f;
        private const int GRADIENT_SIZE = 128;
        //Iggy blend modes the canvas draws with a fixed blend state (vertex colors are not premultiplied, so multiply and
        //screen are exact only for opaque pixels). The game draws every mode.
        private static readonly BlendState MultiplyBlend = new BlendState()
        {
            ColorSourceBlend = Blend.DestinationColor, ColorDestinationBlend = Blend.InverseSourceAlpha, AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
        };
        private static readonly BlendState ScreenBlend = new BlendState()
        {
            ColorSourceBlend = Blend.InverseDestinationColor, ColorDestinationBlend = Blend.One, AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
        };
        private static readonly BlendState LightenBlend = new BlendState()
        {
            ColorBlendFunction = BlendFunction.Max, ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
            AlphaBlendFunction = BlendFunction.Max, AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
        };
        private static readonly BlendState DarkenBlend = new BlendState()
        {
            ColorBlendFunction = BlendFunction.Min, ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
            AlphaBlendFunction = BlendFunction.Max, AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
        };
        private static readonly BlendState SubtractBlend = new BlendState()
        {
            ColorBlendFunction = BlendFunction.ReverseSubtract, ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.One,
            AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
        };
        //Color transforms with add terms make a texture copy each. All copies are dropped at this count.
        private const int MAX_TINTED_TEXTURES = 256;
        private static readonly Color BackgroundColor = new Color(48, 48, 48);
        private static readonly Color StageColor = new Color(30, 30, 30);
        private static readonly Color MissingTextureColor = new Color(255, 0, 255, 64);
        private static readonly Color SelectionColor = new Color(80, 160, 255);
        //Size of the placeholder for a texture without a bitmap record that could not be read
        private const int MISSING_TEXTURE_SIZE = 64;

        private WpfGraphicsDeviceService deviceService;
        private BasicEffect effect;
        private Texture2D white;
        private readonly BlendState maskBlend = new BlendState() { ColorWriteChannels = ColorWriteChannels.None };
        private readonly Dictionary<(int Level, StencilOperation Operation), DepthStencilState> stencilStates = new Dictionary<(int, StencilOperation), DepthStencilState>();

        private readonly Dictionary<(IggyRecord Shape, ushort Ratio), List<FillMesh>> meshes = new Dictionary<(IggyRecord, ushort), List<FillMesh>>();
        private readonly Dictionary<object, Image> images = new Dictionary<object, Image>();
        private readonly Dictionary<(object Source, ColorTransform Transform), Texture2D> tintedTextures = new Dictionary<(object, ColorTransform), Texture2D>();

        private IggyDocument document;
        private int stencilLevel;
        private StencilOperation maskOperation = StencilOperation.Keep;
        private VertexPositionColorTexture[] vertices = new VertexPositionColorTexture[0];
        //Scale-9 grid of the sprite whose display list is being drawn, or null
        private ScaleGrid scaleGrid;
        private int selectionDepth;
        private BoundingBox drawnBounds, selectionBounds;
        //Bounds of each object of the shown timeline in the last draw, in draw order, for clicks
        private readonly List<(IggyPlace Place, BoundingBox Bounds)> hitBoxes = new List<(IggyPlace, BoundingBox)>();
        private BoundingBox topBounds;
        //Sprite nesting while drawing: 0 for the objects of the shown timeline
        private int nesting;
        private bool fitPending;
        //The view fits again when the canvas size changes, until the user pans or zooms
        private bool cameraMoved;
        private Point fittedSize;

        //Camera: stage point at the view center and screen pixels per stage pixel
        private Vector2 cameraCenter;
        private float zoom = 1;
        private System.Windows.Point? dragStart;
        //A right drag pans, so only a right click without a drag opens the context menu
        private System.Windows.Point rightDownPosition;
        private bool rightDragged;

        //Drag of the selected object. Its matrix is replaced by dragMatrix until the drag ends.
        private enum DragMode { None, Pan, Move, Scale, Rotate }
        private DragMode dragMode;
        private Vector2 dragStartStage, dragPivot;
        private Matrix dragStartMatrix, dragMatrix;
        //Handle size and click distance in screen pixels
        private const float HANDLE_SIZE = 8, HANDLE_REACH = 8, ROTATE_HANDLE_OFFSET = 24;
        public const string RECORD_DRAG_FORMAT = "IggyEditor.CharacterId";

        /// <summary>A click on an object of the shown timeline (its creating place), or null for a click on empty space.</summary>
        public event Action<IggyPlace> PlaceClicked;
        /// <summary>A move, scale or rotate drag of SelectedObject ended with this matrix.</summary>
        public event Action<IggyMatrix> TransformFinished;
        public event Action<int, Vector2> RecordDropped;
        /// <summary>A texture could not be read. Raised once per texture, from the render loop.</summary>
        public event Action<string> TextureFailed;

        //Editor only: objects (by creating place) that are not drawn
        public HashSet<IggyPlace> HiddenPlaces { get; } = new HashSet<IggyPlace>();
        private bool CanTransform => commands != null && SelectedObject != null;

        public IggyDocument Document
        {
            get => document;
            set
            {
                document = value;
                ClearCaches();
            }
        }

        //What to draw: a timeline at Frame, or one record, or one texture
        private List<IggyTimelineCommand> commands;
        private int? recordId;
        private IggyTextureEntry texture;
        private bool isRootTimeline;

        public int Frame { get; set; }
        public DisplayObject SelectedObject { get; set; }
        //When set, nested sprites show their rest frame instead of the frames played since they were placed
        public bool NestedAtRestFrame { get; set; } = true;

        public void ShowTimeline(List<IggyTimelineCommand> timeline, bool isRoot) => Show(timeline, isRoot, null, null);

        public void ShowRecord(int characterId) => Show(null, false, characterId, null);

        public void ShowTexture(IggyTextureEntry entry) => Show(null, false, null, entry);

        private void Show(List<IggyTimelineCommand> timeline, bool isRoot, int? characterId, IggyTextureEntry entry)
        {
            commands = timeline;
            isRootTimeline = isRoot;
            recordId = characterId;
            texture = entry;
            Frame = 0;
            SelectedObject = null;
            FitView();
        }

        public void FitView()
        {
            fitPending = true;
            cameraMoved = false;
        }

        #region Setup
        protected override void Initialize()
        {
            //WpfInterop needs the device service created inside Initialize, before base.Initialize()
            deviceService = new WpfGraphicsDeviceService(this);
            base.Initialize();

            effect = new BasicEffect(GraphicsDevice) { VertexColorEnabled = true, TextureEnabled = true, LightingEnabled = false };
            white = new Texture2D(GraphicsDevice, 1, 1);
            white.SetData(new[] { Color.White });

            MouseWheel += Canvas_MouseWheel;
            MouseDown += Canvas_MouseDown;
            MouseMove += Canvas_MouseMove;
            MouseUp += Canvas_MouseUp;
            ContextMenuOpening += (sender, e) => e.Handled = rightDragged;
            AllowDrop = true;
            DragOver += Canvas_DragOver;
            Drop += Canvas_Drop;
        }

        /// <summary>Drop the meshes and text images after a record edit. Textures stay.</summary>
        public void Invalidate()
        {
            meshes.Clear();
            thumbnails.Clear();

            foreach (var text in images.Where(image => image.Key is IggyEditText).ToList())
            {
                text.Value?.Texture?.Dispose();
                images.Remove(text.Key);
            }

            ClearTintedTextures();
        }

        private void ClearCaches()
        {
            ClearTextures();
            meshes.Clear();
            Show(null, false, null, null);
        }

        public void ClearTextures()
        {
            //GetImage caches null for edit text that failed to render
            foreach (Image image in images.Values)
                image?.Texture?.Dispose();

            images.Clear();
            thumbnails.Clear();
            ClearTintedTextures();
        }

        private void ClearTintedTextures()
        {
            foreach (Texture2D tinted in tintedTextures.Values)
                tinted.Dispose();

            tintedTextures.Clear();
        }
        #endregion

        #region Camera
        private float PixelScale => ActualWidth > 0 ? (float)(GraphicsDevice.Viewport.Width / ActualWidth) : 1;

        public Vector2 ScreenToStage(System.Windows.Point point)
        {
            var screen = new Vector2((float)point.X, (float)point.Y) * PixelScale;
            var center = new Vector2(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height) / 2;
            return (screen - center) / zoom + cameraCenter;
        }

        private void Canvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            System.Windows.Point position = e.GetPosition(this);
            Vector2 before = ScreenToStage(position);
            zoom = MathHelper.Clamp(zoom * (e.Delta > 0 ? 1.15f : 1 / 1.15f), 0.02f, 50f);
            cameraCenter += before - ScreenToStage(position);
            cameraMoved = true;
        }

        private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            System.Windows.Point position = e.GetPosition(this);
            dragStart = position;
            dragStartStage = ScreenToStage(position);

            switch (e.ChangedButton)
            {
                case MouseButton.Left:
                    dragMode = GetLeftDragMode(dragStartStage);
                    break;
                case MouseButton.Right:
                    rightDownPosition = position;
                    rightDragged = false;
                    PlaceClicked?.Invoke(commands == null ? null : HitTest(dragStartStage));
                    dragMode = DragMode.Pan;
                    break;
                default:
                    dragMode = DragMode.Pan;
                    break;
            }

            CaptureMouse();
        }

        //A handle of the selection, else the object under the point (selected and moved), else empty space (pan)
        private DragMode GetLeftDragMode(Vector2 point)
        {
            if (CanTransform && HasArea(selectionBounds))
            {
                Vector2[] corners = GetCorners(selectionBounds);
                float reach = HANDLE_REACH * PixelScale / zoom;

                if (Vector2.Distance(point, GetRotateHandle(selectionBounds)) <= reach)
                {
                    StartTransform(GetCenter(selectionBounds));
                    return DragMode.Rotate;
                }

                for (int i = 0; i < corners.Length; i++)
                {
                    if (Vector2.Distance(point, corners[i]) <= reach)
                    {
                        StartTransform(corners[(i + 2) % 4]);
                        return DragMode.Scale;
                    }
                }
            }

            if (commands == null)
                return DragMode.Pan;

            IggyPlace hit = HitTest(point);
            PlaceClicked?.Invoke(hit);

            if (hit == null || SelectedObject?.Place != hit)
                return DragMode.Pan;

            StartTransform(point);
            return DragMode.Move;
        }

        private IggyPlace HitTest(Vector2 point) => hitBoxes.AsEnumerable().Reverse().Where(box => Contains(box.Bounds, point)).Select(box => box.Place).FirstOrDefault();

        private void StartTransform(Vector2 pivot)
        {
            dragPivot = pivot;
            dragStartMatrix = ToXna(SelectedObject.Matrix);
            dragMatrix = dragStartMatrix;
        }

        private void Canvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!dragStart.HasValue)
                return;

            System.Windows.Point position = e.GetPosition(this);
            Vector2 point = ScreenToStage(position);

            switch (dragMode)
            {
                case DragMode.Pan:
                    rightDragged |= e.RightButton == MouseButtonState.Pressed && (position - rightDownPosition).Length > System.Windows.SystemParameters.MinimumHorizontalDragDistance;
                    cameraCenter -= point - ScreenToStage(dragStart.Value);
                    cameraMoved = true;
                    dragStart = position;
                    break;
                case DragMode.Move:
                    dragMatrix = dragStartMatrix * Matrix.CreateTranslation(point.X - dragStartStage.X, point.Y - dragStartStage.Y, 0);
                    break;
                case DragMode.Scale:
                    Vector2 from = dragStartStage - dragPivot, to = point - dragPivot;
                    float scaleX = Math.Abs(from.X) > 0.01f ? to.X / from.X : 1;
                    float scaleY = Math.Abs(from.Y) > 0.01f ? to.Y / from.Y : 1;

                    //Shift keeps the aspect ratio
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                        scaleX = scaleY = Math.Abs(scaleX) > Math.Abs(scaleY) ? scaleX : scaleY;

                    dragMatrix = dragStartMatrix * AroundPivot(Matrix.CreateScale(scaleX, scaleY, 1));
                    break;
                case DragMode.Rotate:
                    Vector2 start = dragStartStage - dragPivot, now = point - dragPivot;
                    dragMatrix = dragStartMatrix * AroundPivot(Matrix.CreateRotationZ((float)(Math.Atan2(now.Y, now.X) - Math.Atan2(start.Y, start.X))));
                    break;
            }
        }

        private Matrix AroundPivot(Matrix change) => Matrix.CreateTranslation(-dragPivot.X, -dragPivot.Y, 0) * change * Matrix.CreateTranslation(dragPivot.X, dragPivot.Y, 0);

        private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            DragMode mode = dragMode;
            dragStart = null;
            ReleaseMouseCapture();

            //The drag matrix is drawn until the edit has changed the place
            if (mode >= DragMode.Move && dragMatrix != dragStartMatrix)
                TransformFinished?.Invoke(FromXna(dragMatrix));

            dragMode = DragMode.None;
        }

        private void Canvas_DragOver(object sender, System.Windows.DragEventArgs e)
        {
            e.Effects = commands != null && e.Data.GetDataPresent(RECORD_DRAG_FORMAT) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
            e.Handled = true;
        }

        private void Canvas_Drop(object sender, System.Windows.DragEventArgs e)
        {
            if (commands == null || !e.Data.GetDataPresent(RECORD_DRAG_FORMAT))
                return;

            e.Handled = true;
            RecordDropped?.Invoke((int)e.Data.GetData(RECORD_DRAG_FORMAT), ScreenToStage(e.GetPosition(this)));
        }

        private static bool Contains(BoundingBox box, Vector2 point) => point.X >= box.Min.X && point.X <= box.Max.X && point.Y >= box.Min.Y && point.Y <= box.Max.Y;

        private static Vector2 GetCenter(BoundingBox box) => new Vector2((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2);

        //Clockwise from the top left, so the opposite corner of i is (i + 2) % 4
        private static Vector2[] GetCorners(BoundingBox box)
        {
            return new[] { new Vector2(box.Min.X, box.Min.Y), new Vector2(box.Max.X, box.Min.Y), new Vector2(box.Max.X, box.Max.Y), new Vector2(box.Min.X, box.Max.Y) };
        }

        private Vector2 GetRotateHandle(BoundingBox box) => new Vector2(GetCenter(box).X, box.Min.Y - ROTATE_HANDLE_OFFSET * PixelScale / zoom);

        private void Fit(BoundingBox bounds)
        {
            Vector3 size = bounds.Max - bounds.Min;

            if (size.X <= 0 || size.Y <= 0)
                return;

            cameraCenter = new Vector2(bounds.Min.X + size.X / 2, bounds.Min.Y + size.Y / 2);
            zoom = 0.9f * Math.Min(GraphicsDevice.Viewport.Width / size.X, GraphicsDevice.Viewport.Height / size.Y);
        }
        #endregion

        #region Draw
        protected override void Draw(GameTime gameTime)
        {
            GraphicsDevice.Clear(ClearOptions.Target | ClearOptions.DepthBuffer | ClearOptions.Stencil, BackgroundColor, 1, 0);

            if (document == null)
                return;

            GraphicsDevice.RasterizerState = RasterizerState.CullNone;
            int width = GraphicsDevice.Viewport.Width;
            int height = GraphicsDevice.Viewport.Height;

            if (!cameraMoved && fittedSize != new Point(width, height))
            {
                fitPending = true;
                fittedSize = new Point(width, height);
            }

            effect.Projection = Matrix.CreateOrthographicOffCenter(0, width, height, 0, -1, 1);
            IggyRect stage = document.Stage;

            //The bounds of what is shown are known only after a draw, so a new view is drawn once to measure it and again to show it.
            //If the measuring draw is shown, the new record shows for one frame with the camera of the record before it.
            if (fitPending)
            {
                DrawScene(width, height);
                fitPending = false;

                if (isRootTimeline)
                    Fit(new BoundingBox(new Vector3(stage.XMin, stage.YMin, 0), new Vector3(stage.XMax, stage.YMax, 0)));
                else if (HasArea(drawnBounds))
                    Fit(drawnBounds);

                GraphicsDevice.Clear(ClearOptions.Target | ClearOptions.DepthBuffer | ClearOptions.Stencil, BackgroundColor, 1, 0);
            }

            DrawScene(width, height);
        }

        private void DrawScene(int width, int height)
        {
            effect.View = Matrix.CreateTranslation(-cameraCenter.X, -cameraCenter.Y, 0) * Matrix.CreateScale(zoom) * Matrix.CreateTranslation(width / 2f, height / 2f, 0);
            drawnBounds = EmptyBounds();
            selectionBounds = EmptyBounds();
            selectionDepth = 0;
            nesting = 0;
            hitBoxes.Clear();
            stencilLevel = 0;
            maskOperation = StencilOperation.Keep;

            IggyRect stage = document.Stage;

            if (isRootTimeline)
                DrawRectangle(stage.XMin, stage.YMin, stage.XMax, stage.YMax, StageColor);

            if (commands != null)
                DrawList(Timeline.GetDisplayList(document, commands, Frame), Matrix.Identity, ColorTransform.Identity, Frame, 1);
            else if (recordId.HasValue)
                DrawRecord(document, recordId.Value, 0, Matrix.Identity, ColorTransform.Identity, 0, 1);
            else if (texture != null)
                DrawTextureEntry(texture);

            if (HasArea(selectionBounds))
            {
                DrawOutline(selectionBounds, SelectionColor);

                if (CanTransform)
                    DrawHandles(selectionBounds);
            }
        }

        private void DrawList(List<DisplayObject> objects, Matrix world, ColorTransform transform, int frame, byte blend)
        {
            var masks = new Stack<DisplayObject>();

            foreach (DisplayObject item in objects)
            {
                //Masks are drawn as plain shapes when a mask is being drawn
                if (maskOperation == StencilOperation.Keep)
                {
                    while (masks.Count > 0 && item.Depth > masks.Peek().ClipDepth)
                        EndMask(masks.Pop(), world, frame);

                    if (item.ClipDepth != 0)
                    {
                        DrawMask(item, world, frame, StencilOperation.Increment);
                        stencilLevel++;
                        masks.Push(item);
                        continue;
                    }
                }

                DrawObject(item, world, transform, frame, blend);
            }

            while (masks.Count > 0)
                EndMask(masks.Pop(), world, frame);
        }

        private void DrawMask(DisplayObject mask, Matrix world, int frame, StencilOperation operation)
        {
            maskOperation = operation;
            DrawObject(mask, world, ColorTransform.Identity, frame, 1);
            maskOperation = StencilOperation.Keep;
        }

        private void EndMask(DisplayObject mask, Matrix world, int frame)
        {
            DrawMask(mask, world, frame, StencilOperation.Decrement);
            stencilLevel--;
        }

        private void DrawObject(DisplayObject item, Matrix parentWorld, ColorTransform parentTransform, int parentFrame, byte parentBlend)
        {
            if (!item.CharacterId.HasValue || HiddenPlaces.Contains(item.Place))
                return;

            //Display lists are rebuilt for each draw, so the selection is matched by its place command
            bool selected = SelectedObject != null && item.Place == SelectedObject.Place;
            bool hitBox = nesting == 0 && maskOperation == StencilOperation.Keep && commands != null;

            if (selected)
                selectionDepth++;

            if (hitBox)
                topBounds = EmptyBounds();

            Matrix local = selected && nesting == 0 && dragMode >= DragMode.Move ? dragMatrix : ToXna(item.Matrix);
            Matrix world = local * parentWorld;
            ColorTransform transform = ColorTransform.From(item.ColorTransform).Then(parentTransform);
            byte blend = item.BlendMode == 1 || item.BlendMode == 0 ? parentBlend : item.BlendMode;
            IggyRecord record = item.Document.GetRecord(item.CharacterId.Value);
            int localFrame = NestedAtRestFrame && record is IggySprite nested ? Timeline.GetRestFrame(nested.Commands) : parentFrame - item.StartFrame;

            if (scaleGrid != null && record is IggyShape gridShape)
            {
                foreach (FillMesh mesh in GetMeshes(gridShape, item.Ratio))
                    DrawMesh(item.Document, mesh, scaleGrid.World, transform, blend, scaleGrid, local);
            }
            else
            {
                DrawRecord(item.Document, item.CharacterId.Value, item.Ratio, world, transform, localFrame, blend);
            }

            if (selected)
                selectionDepth--;

            if (hitBox && HasArea(topBounds))
                hitBoxes.Add((item.Place, topBounds));
        }

        private void DrawRecord(IggyDocument owner, int characterId, ushort ratio, Matrix world, ColorTransform transform, int frame, byte blend)
        {
            switch (owner.GetRecord(characterId))
            {
                case IggyShape shape:
                    foreach (FillMesh mesh in GetMeshes(shape, ratio))
                        DrawMesh(owner, mesh, world, transform, blend);
                    break;
                case IggySprite sprite:
                    int frameCount = Math.Max(1, (int)sprite.FrameCount);
                    int localFrame = MathHelper.Clamp(frame, 0, frameCount - 1);
                    List<DisplayObject> objects = Timeline.GetDisplayList(owner, sprite.Commands, localFrame);
                    ScaleGrid outerGrid = scaleGrid;
                    scaleGrid = ScaleGrid.Create(sprite, objects, world);
                    nesting++;
                    DrawList(objects, world, transform, localFrame, blend);
                    nesting--;
                    scaleGrid = outerGrid;
                    break;
                case IggyBitmap bitmap:
                    DrawImage(GetBitmapImage(owner, characterId), 0, 0, bitmap.Width, bitmap.Height, world, transform, blend);
                    break;
                case IggyEditText text:
                    Image textImage = GetTextImage(text);

                    if (textImage != null)
                        DrawImage(textImage, textImage.TextBounds.XMin, textImage.TextBounds.YMin, textImage.TextBounds.XMax, textImage.TextBounds.YMax, world, transform, blend);
                    break;
            }
        }

        private List<FillMesh> GetMeshes(IggyShape shape, ushort ratio)
        {
            if (shape.Type != RecordType.MorphShape)
                ratio = 0;

            if (!meshes.TryGetValue((shape, ratio), out List<FillMesh> result))
            {
                result = ShapeMesh.Build(shape, ratio / 65535f);
                meshes[(shape, ratio)] = result;
            }

            return result;
        }

        /// <param name="grid">Scale-9 grid of the sprite the shape is placed in, with the shape's placement matrix in gridChild.</param>
        private void DrawMesh(IggyDocument owner, FillMesh mesh, Matrix world, ColorTransform transform, byte blend, ScaleGrid grid = null, Matrix gridChild = default)
        {
            if (mesh.Triangles.Length == 0)
                return;

            Vector2[] positions = mesh.Triangles;
            Vector2[] uvPositions = null;

            if (grid != null)
                (positions, uvPositions) = grid.Apply(mesh.Triangles, gridChild);

            IggyFillStyle style = mesh.Style;

            //A bitmap fill without a bitmap ID names no texture, so it is not a missing texture. It draws nothing but can still be clicked.
            if (style.IsBitmap && !style.BitmapId.HasValue)
            {
                AddBounds(positions, world);
                return;
            }

            Texture2D fillTexture = white;
            SamplerState sampler = SamplerState.PointClamp;
            Color color = transform.Apply(ToColor(mesh.ColorRgba));
            Matrix toTexture = Matrix.Identity;
            Vector2 size = Vector2.One;

            if (style.IsBitmap || style.IsGradient)
            {
                Image image = style.IsGradient ? GetGradientImage(style.Gradient, style.Type) : GetBitmapImage(owner, style.BitmapId.Value);
                color = MissingTextureColor;

                if (image?.Texture != null)
                {
                    (fillTexture, color) = GetTintedTexture(image, transform);
                    sampler = GetSampler(style.Type);
                    toTexture = Matrix.Invert(ToXna(mesh.FillMatrix));
                    size = style.IsGradient ? new Vector2(2 * GRADIENT_HALF) : GetBitmapSize(owner, style.BitmapId.Value);

                    if (style.IsGradient)
                        toTexture *= Matrix.CreateTranslation(GRADIENT_HALF, GRADIENT_HALF, 0);
                }
            }

            Submit(positions, color, toTexture, size, fillTexture, sampler, world, blend, uvPositions);
            AddBounds(positions, world);
        }

        private void DrawImage(Image image, float xMin, float yMin, float xMax, float yMax, Matrix world, ColorTransform transform, byte blend)
        {
            if (image == null)
                return;

            Vector2[] corners = Quad(xMin, yMin, xMax, yMax);
            Texture2D imageTexture = white;
            Color color = MissingTextureColor;

            if (image.Texture != null)
                (imageTexture, color) = GetTintedTexture(image, transform);

            Submit(corners, color, Matrix.CreateTranslation(-xMin, -yMin, 0), new Vector2(xMax - xMin, yMax - yMin), imageTexture, SamplerState.LinearClamp, world, blend);
            AddBounds(corners, world);
        }

        private void DrawTextureEntry(IggyTextureEntry entry)
        {
            Image image = GetImage(entry, () => LoadTexture(entry.Data, $"texture {entry.TextureId}"));
            float width = image.Pixels != null ? image.Width : MISSING_TEXTURE_SIZE, height = image.Pixels != null ? image.Height : MISSING_TEXTURE_SIZE;

            //Draw at the authored size of the bitmap record, as the game does (the DDS is often 1.5 times bigger)
            if (document.GetRecord(entry.TextureId) is IggyBitmap bitmap)
            {
                width = bitmap.Width;
                height = bitmap.Height;
            }

            DrawImage(image, 0, 0, width, height, Matrix.Identity, ColorTransform.Identity, 1);
        }

        private void DrawRectangle(float xMin, float yMin, float xMax, float yMax, Color color)
        {
            Submit(Quad(xMin, yMin, xMax, yMax), color, Matrix.Identity, Vector2.One, white, SamplerState.PointClamp, Matrix.Identity, 1);
        }

        private static Vector2[] Quad(float xMin, float yMin, float xMax, float yMax)
        {
            return new[] { new Vector2(xMin, yMin), new Vector2(xMax, yMin), new Vector2(xMax, yMax), new Vector2(xMin, yMin), new Vector2(xMax, yMax), new Vector2(xMin, yMax) };
        }

        private void DrawHandles(BoundingBox bounds)
        {
            float half = HANDLE_SIZE / 2 * PixelScale / zoom;

            foreach (Vector2 corner in GetCorners(bounds))
                DrawRectangle(corner.X - half, corner.Y - half, corner.X + half, corner.Y + half, SelectionColor);

            Vector2 rotate = GetRotateHandle(bounds);
            DrawRectangle(rotate.X - half / 4, rotate.Y + half, rotate.X + half / 4, bounds.Min.Y, SelectionColor);
            DrawRectangle(rotate.X - half, rotate.Y - half, rotate.X + half, rotate.Y + half, Color.Orange);
        }

        private void DrawOutline(BoundingBox bounds, Color color)
        {
            float line = 1.5f / zoom;
            float xMin = bounds.Min.X, yMin = bounds.Min.Y, xMax = bounds.Max.X, yMax = bounds.Max.Y;
            DrawRectangle(xMin - line, yMin - line, xMax + line, yMin, color);
            DrawRectangle(xMin - line, yMax, xMax + line, yMax + line, color);
            DrawRectangle(xMin - line, yMin, xMin, yMax, color);
            DrawRectangle(xMax, yMin, xMax + line, yMax, color);
        }

        /// <summary>
        /// Draw triangles in local pixels. UVs are uvPositions (or the positions) through toTexture, divided by textureSize.
        /// </summary>
        private void Submit(Vector2[] positions, Color color, Matrix toTexture, Vector2 textureSize, Texture2D drawTexture, SamplerState sampler, Matrix world, byte blend, Vector2[] uvPositions = null)
        {
            uvPositions = uvPositions ?? positions;

            //DrawUserPrimitives copies the vertices, so one buffer is used for every draw
            if (vertices.Length < positions.Length)
                vertices = new VertexPositionColorTexture[positions.Length];

            for (int i = 0; i < positions.Length; i++)
                vertices[i] = new VertexPositionColorTexture(new Vector3(positions[i], 0), color, Vector2.Transform(uvPositions[i], toTexture) / textureSize);

            if (maskOperation != StencilOperation.Keep)
            {
                GraphicsDevice.BlendState = maskBlend;
                //Equal stops overlapping triangles from counting twice
                GraphicsDevice.DepthStencilState = GetStencilState(stencilLevel, maskOperation);
            }
            else
            {
                GraphicsDevice.BlendState = GetBlendState(blend);
                GraphicsDevice.DepthStencilState = GetStencilState(stencilLevel, StencilOperation.Keep);
            }

            GraphicsDevice.SamplerStates[0] = sampler;
            effect.World = world;

            foreach (EffectPass pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                //XenoKit's MonoGame fork does not bind effect samplers in EffectPass.Apply (SetShaderSamplers is commented out)
                GraphicsDevice.Textures[0] = drawTexture;
                GraphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleList, vertices, 0, positions.Length / 3);
            }
        }

        /// <summary>
        /// Content draws where the stencil equals the mask level. A mask adds one level where it covers, and after its
        /// content it is drawn again one level up to take that level away.
        /// </summary>
        private DepthStencilState GetStencilState(int reference, StencilOperation operation)
        {
            //Outside masks every pixel is level 0, so no test is needed
            if (reference == 0 && operation == StencilOperation.Keep)
                return DepthStencilState.None;

            if (!stencilStates.TryGetValue((reference, operation), out DepthStencilState state))
            {
                state = new DepthStencilState()
                {
                    DepthBufferEnable = false,
                    StencilEnable = true,
                    StencilFunction = CompareFunction.Equal,
                    ReferenceStencil = reference,
                    StencilPass = operation
                };
                stencilStates[(reference, operation)] = state;
            }

            return state;
        }

        /// <summary>Normal and the modes GetBlendState draws. The others draw as normal on the canvas.</summary>
        public static bool DrawsBlendMode(byte blend) => (IggyBlendMode)blend == IggyBlendMode.Normal || GetBlendState(blend) != BlendState.NonPremultiplied;

        //Other modes (layer, difference, invert, alpha, erase, overlay, hard light) read the frame buffer in a shader, so they draw as normal here
        private static BlendState GetBlendState(byte blend)
        {
            switch ((IggyBlendMode)blend)
            {
                case IggyBlendMode.Multiply: return MultiplyBlend;
                case IggyBlendMode.Screen: return ScreenBlend;
                case IggyBlendMode.Lighten: return LightenBlend;
                case IggyBlendMode.Darken: return DarkenBlend;
                case IggyBlendMode.Add: return BlendState.Additive;
                case IggyBlendMode.Subtract: return SubtractBlend;
                default: return BlendState.NonPremultiplied;
            }
        }

        private static SamplerState GetSampler(IggyFillType type)
        {
            switch (type)
            {
                case IggyFillType.RepeatingBitmap:
                    return SamplerState.LinearWrap;
                case IggyFillType.RepeatingBitmapNoSmoothing:
                    return SamplerState.PointWrap;
                case IggyFillType.ClippedBitmapNoSmoothing:
                    return SamplerState.PointClamp;
                default:
                    return SamplerState.LinearClamp;
            }
        }

        private void AddBounds(Vector2[] positions, Matrix world)
        {
            bool top = commands != null && maskOperation == StencilOperation.Keep;

            if (!fitPending && selectionDepth == 0 && !top)
                return;

            foreach (Vector2 position in positions)
            {
                var point = new Vector3(Vector2.Transform(position, world), 0);

                if (fitPending)
                    drawnBounds = Grow(drawnBounds, point);

                if (selectionDepth > 0)
                    selectionBounds = Grow(selectionBounds, point);

                if (top)
                    topBounds = Grow(topBounds, point);
            }
        }

        private static BoundingBox EmptyBounds() => new BoundingBox(new Vector3(float.MaxValue), new Vector3(float.MinValue));

        private static bool HasArea(BoundingBox box) => box.Min.X <= box.Max.X;

        private static BoundingBox Grow(BoundingBox box, Vector3 point) => new BoundingBox(Vector3.Min(box.Min, point), Vector3.Max(box.Max, point));
        #endregion

        #region Thumbnails
        public const int THUMBNAIL_SIZE = 40;
        private RenderTarget2D thumbnailTarget;
        //Keyed by (owner document, character ID) or texture entry. Dropped with the meshes and textures they were drawn from.
        private readonly Dictionary<object, System.Windows.Media.ImageSource> thumbnails = new Dictionary<object, System.Windows.Media.ImageSource>();

        /// <summary>The record drawn at frame 1 and fit into a square, or null before the canvas has a device or when it draws nothing.</summary>
        public System.Windows.Media.ImageSource GetThumbnail(IggyDocument owner, int characterId) =>
            GetThumbnail((owner, characterId), () => DrawRecord(owner, characterId, 0, Matrix.Identity, ColorTransform.Identity, 0, 1));

        public System.Windows.Media.ImageSource GetThumbnail(IggyTextureEntry entry) => GetThumbnail(entry, () => DrawTextureEntry(entry));

        private System.Windows.Media.ImageSource GetThumbnail(object key, Action draw)
        {
            if (document == null || GraphicsDevice == null)
                return null;

            if (!thumbnails.TryGetValue(key, out var thumbnail))
            {
                thumbnail = RenderThumbnail(draw);
                thumbnails[key] = thumbnail;
            }

            return thumbnail;
        }

        //Draws twice: once to find the bounds, once fit into the square. The canvas state is put back for the next frame.
        private System.Windows.Media.ImageSource RenderThumbnail(Action draw)
        {
            thumbnailTarget ??= new RenderTarget2D(GraphicsDevice, THUMBNAIL_SIZE, THUMBNAIL_SIZE, false, SurfaceFormat.Color, DepthFormat.Depth24Stencil8);
            RenderTargetBinding[] oldTargets = GraphicsDevice.GetRenderTargets();
            Viewport oldViewport = GraphicsDevice.Viewport;
            Matrix oldView = effect.View, oldProjection = effect.Projection;
            BoundingBox oldDrawn = drawnBounds, oldSelection = selectionBounds;
            bool oldFitPending = fitPending;
            int oldSelectionDepth = selectionDepth;

            try
            {
                GraphicsDevice.SetRenderTarget(thumbnailTarget);
                GraphicsDevice.RasterizerState = RasterizerState.CullNone;
                effect.Projection = Matrix.CreateOrthographicOffCenter(0, THUMBNAIL_SIZE, THUMBNAIL_SIZE, 0, -1, 1);
                effect.View = Matrix.Identity;
                fitPending = true;
                selectionDepth = 0;
                drawnBounds = EmptyBounds();
                GraphicsDevice.Clear(ClearOptions.Target | ClearOptions.DepthBuffer | ClearOptions.Stencil, StageColor, 1, 0);
                draw();

                if (!HasArea(drawnBounds))
                    return null;

                Vector3 size = drawnBounds.Max - drawnBounds.Min;
                float scale = 0.9f * THUMBNAIL_SIZE / Math.Max(Math.Max(size.X, size.Y), 0.01f);
                effect.View = Matrix.CreateTranslation(-(drawnBounds.Min.X + size.X / 2), -(drawnBounds.Min.Y + size.Y / 2), 0) * Matrix.CreateScale(scale) *
                    Matrix.CreateTranslation(THUMBNAIL_SIZE / 2f, THUMBNAIL_SIZE / 2f, 0);
                GraphicsDevice.Clear(ClearOptions.Target | ClearOptions.DepthBuffer | ClearOptions.Stencil, StageColor, 1, 0);
                draw();

                var pixels = new Color[THUMBNAIL_SIZE * THUMBNAIL_SIZE];
                thumbnailTarget.GetData(pixels);
                var bgra = new byte[pixels.Length * 4];

                for (int i = 0; i < pixels.Length; i++)
                {
                    bgra[i * 4] = pixels[i].B;
                    bgra[i * 4 + 1] = pixels[i].G;
                    bgra[i * 4 + 2] = pixels[i].R;
                    bgra[i * 4 + 3] = 255;
                }

                var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(THUMBNAIL_SIZE, THUMBNAIL_SIZE, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, bgra, THUMBNAIL_SIZE * 4);
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                GraphicsDevice.SetRenderTargets(oldTargets);
                GraphicsDevice.Viewport = oldViewport;
                effect.View = oldView;
                effect.Projection = oldProjection;
                drawnBounds = oldDrawn;
                selectionBounds = oldSelection;
                fitPending = oldFitPending;
                selectionDepth = oldSelectionDepth;
            }
        }
        #endregion

        #region Images
        /// <summary>A texture and its pixels (straight RGBA), kept to build color transformed copies.</summary>
        private class Image
        {
            public int Width, Height;
            public Color[] Pixels;
            public Texture2D Texture;
            //Edit text only: where the text is drawn, which is bigger than the record bounds for a grown auto size text
            public IggyRect TextBounds;
        }

        private Image GetImage(object key, Func<Image> load)
        {
            if (!images.TryGetValue(key, out Image image))
            {
                image = load();

                if (image != null && image.Pixels != null)
                {
                    image.Texture = new Texture2D(GraphicsDevice, image.Width, image.Height, false, SurfaceFormat.Color);
                    image.Texture.SetData(image.Pixels);
                }

                images[key] = image;
            }

            return image;
        }

        /// <summary>Without a texture the image has no pixels and draws as a placeholder.</summary>
        private Image GetBitmapImage(IggyDocument owner, int bitmapId)
        {
            return GetImage((owner, bitmapId), () =>
            {
                IggyTextureEntry entry = owner.GetTexture(bitmapId);
                return entry != null ? LoadTexture(entry.Data, $"texture {bitmapId} of {System.IO.Path.GetFileName(owner.Path)}") : new Image();
            });
        }

        private static Vector2 GetBitmapSize(IggyDocument owner, int bitmapId)
        {
            return owner.GetRecord(bitmapId) is IggyBitmap bitmap ? new Vector2(bitmap.Width, bitmap.Height) : Vector2.One;
        }

        private Image GetTextImage(IggyEditText text)
        {
            return GetImage(text, () =>
            {
                var rendered = TextImage.Render(text);

                if (!rendered.HasValue)
                    return null;

                var pixels = new Color[rendered.Value.Width * rendered.Value.Height];

                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = new Color(rendered.Value.Rgba[4 * i], rendered.Value.Rgba[4 * i + 1], rendered.Value.Rgba[4 * i + 2], rendered.Value.Rgba[4 * i + 3]);

                return new Image() { Width = rendered.Value.Width, Height = rendered.Value.Height, Pixels = pixels, TextBounds = rendered.Value.Bounds };
            });
        }

        /// <summary>Linear gradients are a 1 pixel high strip, radial and focal ones a square with the ratio as distance from the center.</summary>
        //Gradient spread, interpolation and focal point are not supported yet
        private Image GetGradientImage(IggyGradient gradient, IggyFillType type)
        {
            return GetImage(gradient, () =>
            {
                bool linear = type == IggyFillType.LinearGradient;
                int height = linear ? 1 : GRADIENT_SIZE;
                var pixels = new Color[GRADIENT_SIZE * height];

                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < GRADIENT_SIZE; x++)
                    {
                        float u = (x + 0.5f) / GRADIENT_SIZE;
                        float v = (y + 0.5f) / GRADIENT_SIZE;
                        float ratio = linear ? u : Math.Min(1, 2 * Vector2.Distance(new Vector2(u, v), new Vector2(0.5f)));
                        pixels[y * GRADIENT_SIZE + x] = GetGradientColor(gradient, ratio * 255);
                    }
                }

                return new Image() { Width = GRADIENT_SIZE, Height = height, Pixels = pixels };
            });
        }

        private static Color GetGradientColor(IggyGradient gradient, float ratio)
        {
            int count = gradient.StopCount;

            if (ratio <= gradient.GetRatio(0))
                return ToColor(gradient.GetColorRgba(0));

            for (int i = 1; i < count; i++)
            {
                if (ratio <= gradient.GetRatio(i))
                {
                    float start = gradient.GetRatio(i - 1);
                    float amount = (ratio - start) / Math.Max(1, gradient.GetRatio(i) - start);
                    return Color.Lerp(ToColor(gradient.GetColorRgba(i - 1)), ToColor(gradient.GetColorRgba(i)), amount);
                }
            }

            return ToColor(gradient.GetColorRgba(count - 1));
        }

        /// <summary>
        /// Multiply terms go in the vertex color. Add terms change the pixels, so a transformed copy of the texture is made
        /// once per transform.
        /// </summary>
        private (Texture2D Texture, Color Color) GetTintedTexture(Image image, ColorTransform transform)
        {
            if (!transform.HasAdd)
                return (image.Texture, transform.Apply(Color.White));

            if (!tintedTextures.TryGetValue((image, transform), out Texture2D tinted))
            {
                if (tintedTextures.Count >= MAX_TINTED_TEXTURES)
                    ClearTintedTextures();

                tinted = new Texture2D(GraphicsDevice, image.Width, image.Height, false, SurfaceFormat.Color);
                tinted.SetData(image.Pixels.Select(transform.Apply).ToArray());
                tintedTextures[(image, transform)] = tinted;
            }

            return (tinted, Color.White);
        }

        /// <summary>
        /// Texture files from mods can hold empty or broken entries (a modded CMNWIN.iggytex has a 0 byte entry). The game
        /// skips them, so the canvas reports them through TextureFailed and draws the missing texture placeholder.
        /// </summary>
        private Image LoadTexture(byte[] dds, string name)
        {
            try
            {
                return LoadDds(dds);
            }
            catch (Exception ex)
            {
                TextureFailed?.Invoke($"{name} is not drawn: {ex.Message}");
                return new Image();
            }
        }

        private static Image LoadDds(byte[] dds)
        {
            if (IggyTextureFile.ReadDdsHeader(dds) == null)
                throw new InvalidDataException($"not a DDS file ({dds?.Length ?? 0} bytes).");

            using (var stream = new MemoryStream(dds))
            using (IImage dds_image = Pfimage.FromStream(stream))
            {
                int bytesPerPixel = dds_image.BitsPerPixel / 8;

                switch (dds_image.Format)
                {
                    case ImageFormat.Rgba32:
                    case ImageFormat.Rgb24:
                    //8 bit luminance, for example texture 409 of sysfont01_ab_tw
                    case ImageFormat.Rgb8:
                        break;
                    default:
                        throw new InvalidDataException($"IggyCanvas: DDS pixel format {dds_image.Format} is not supported.");
                }

                var pixels = new Color[dds_image.Width * dds_image.Height];

                for (int y = 0; y < dds_image.Height; y++)
                {
                    for (int x = 0; x < dds_image.Width; x++)
                    {
                        int at = y * dds_image.Stride + x * bytesPerPixel;
                        byte alpha = bytesPerPixel == 4 ? dds_image.Data[at + 3] : (byte)255;

                        //Pfim gives BGR(A) byte order
                        pixels[y * dds_image.Width + x] = bytesPerPixel == 1
                            ? new Color(dds_image.Data[at], dds_image.Data[at], dds_image.Data[at], alpha)
                            : new Color(dds_image.Data[at + 2], dds_image.Data[at + 1], dds_image.Data[at], alpha);
                    }
                }

                return new Image() { Width = dds_image.Width, Height = dds_image.Height, Pixels = pixels };
            }
        }
        #endregion

        /// <summary>Iggy x' = A*x + C*y + Tx, y' = B*x + D*y + Ty. XNA multiplies row vectors, so A and B are the first row.</summary>
        public static Matrix ToXna(IggyMatrix matrix)
        {
            return new Matrix(matrix.A, matrix.B, 0, 0, matrix.C, matrix.D, 0, 0, 0, 0, 1, 0, matrix.Tx, matrix.Ty, 0, 1);
        }

        public static IggyMatrix FromXna(Matrix matrix)
        {
            return new IggyMatrix() { A = matrix.M11, B = matrix.M12, C = matrix.M21, D = matrix.M22, Tx = matrix.M41, Ty = matrix.M42 };
        }

        //Iggy colors are RGBA bytes, read as a little endian u32
        private static Color ToColor(uint rgba) => new Color((byte)rgba, (byte)(rgba >> 8), (byte)(rgba >> 16), (byte)(rgba >> 24));
    }

    /// <summary>Flash color transform: color * Multiply + Add, per channel on a 0 to 1 scale.</summary>
    public readonly struct ColorTransform : IEquatable<ColorTransform>
    {
        public static readonly ColorTransform Identity = new ColorTransform(Vector4.One, Vector4.Zero);

        public readonly Vector4 Multiply;
        public readonly Vector4 Add;

        public ColorTransform(Vector4 multiply, Vector4 add)
        {
            Multiply = multiply;
            Add = add;
        }

        public bool HasAdd => Add != Vector4.Zero;

        public static ColorTransform From(IggyColorTransform transform)
        {
            if (transform == null)
                return Identity;

            Vector4 multiply = transform.HasMultiply
                ? new Vector4(transform.GetMultiply(0), transform.GetMultiply(1), transform.GetMultiply(2), transform.GetMultiply(3))
                : Vector4.One;
            Vector4 add = transform.HasAdd
                ? new Vector4(transform.GetAdd(0), transform.GetAdd(1), transform.GetAdd(2), transform.GetAdd(3)) / 255f
                : Vector4.Zero;

            return new ColorTransform(multiply, add);
        }

        /// <summary>This transform followed by parent.</summary>
        public ColorTransform Then(ColorTransform parent)
        {
            return new ColorTransform(Multiply * parent.Multiply, Add * parent.Multiply + parent.Add);
        }

        public Color Apply(Color color)
        {
            return new Color(Vector4.Clamp(color.ToVector4() * Multiply + Add, Vector4.Zero, Vector4.One));
        }

        public bool Equals(ColorTransform other) => Multiply == other.Multiply && Add == other.Add;
        public override bool Equals(object obj) => obj is ColorTransform other && Equals(other);
        public override int GetHashCode() => Multiply.GetHashCode() * 31 + Add.GetHashCode();
    }
}
