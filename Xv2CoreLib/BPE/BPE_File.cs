using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xv2CoreLib.Color;
using Xv2CoreLib.Resource.UndoRedo;
using YAXLib;

namespace Xv2CoreLib.BPE
{
    public static class BpeColors
    {
        public static void AccumulateUsedColors(float r, float g, float b, Xv2ColorAccumulator accumulator)
        {
            Xv2Color color = new Xv2Color(r, g, b);

            if (!color.IsWhiteOrBlack)
                accumulator.AddColor(color);
        }

        /// <summary>
        /// Shifts the hue, saturation and lightness of the color, or sets its hue for a hue set. Returns false for white and black, which stay the same.
        /// </summary>
        public static bool TryChangeHue(float r, float g, float b, HueAdjustmentInput input, out Xv2Color newColor)
        {
            Xv2Color color = new Xv2Color(r, g, b);
            newColor = color;
            if (color.IsWhiteOrBlack) return false;

            newColor = input.HueSet ? color.ApplyHueSet((int)input.Hue, input.Variance) : color.ApplyHueAdjustment((int)input.Hue, (float)input.Saturation, (float)input.Lightness);
            return true;
        }
    }

    
    public enum BpeType
    {
        Blur = 0,
        WhiteShine = 1,
        ColorFilter = 2,
        Disorientation = 4,
        Zoom = 6,
        Hue = 8,
        BodyOutline = 9,
        Fog = 10
    }

    [YAXSerializeAs("BPE")]
    public class BPE_File : ISorting
    {
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_Entry")]
        public List<BPE_Entry> Entries { get; set; } = new List<BPE_Entry>();

        public byte[] SaveToBytes()
        {
            return new Deserializer(this).bytes.ToArray();
        }

        public static BPE_File Load(byte[] bytes)
        {
            return new Parser(bytes).GetBpeFile();
        }

        public void SaveBinary(string path)
        {
            if (!Directory.Exists(Path.GetDirectoryName(path)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
            }
            new Deserializer(this, path);
        }

        public void SortEntries()
        {
            Entries.Sort((x, y) => x.SortID - y.SortID);
        }

    }
    
    public class BPE_Entry : IInstallable
    {
        [YAXDontSerialize]
        public int SortID { get { return int.Parse(Index); } }

        [YAXAttributeForClass]
        [BindingAutoId]
        public string Index { get; set; } //int32
        [YAXAttributeForClass]
        public int I_00 { get; set; }
        [YAXAttributeForClass]
        [YAXSerializeAs("Duration")]
        public ushort I_04 { get; set; }
        [YAXAttributeForClass]
        public ushort I_06 { get; set; }
        [YAXAttributeForClass]
        public ushort I_08 { get; set; }

        
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_SubEntry")]
        public List<BPE_SubEntry> SubEntries { get; set; } = new List<BPE_SubEntry>();

        

    }

    [YAXSerializeAs("BPE_SubEntry")]
    public class BPE_SubEntry
    {
        [YAXAttributeForClass]
        [YAXSerializeAs("Type")]
        public BpeType BpeType { get; set; } //Int32
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public ushort I_04 { get; set; }
        [YAXAttributeFor("End_Time")]
        [YAXSerializeAs("value")]
        public ushort I_06 { get; set; }
        [YAXAttributeFor("I_08")]
        [YAXSerializeAs("value")]
        public ushort I_08 { get; set; }
        [YAXAttributeFor("I_10")]
        [YAXSerializeAs("value")]
        public ushort I_10 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("F_20")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("F_24")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_24 { get; set; }
        [YAXAttributeFor("F_28")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("F_32")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0##########")]
        public float F_32 { get; set; }
        [YAXAttributeFor("I_36")]
        [YAXSerializeAs("value")]
        public int I_36 { get; set; }
        [YAXAttributeFor("I_40")]
        [YAXSerializeAs("value")]
        public ushort I_40 { get; set; }

        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Blur")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type0> Type0 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "WhiteShine")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type1> Type1 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_Type2")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type2> Type2 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_Type3")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type3> Type3 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Disorientation")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type4> Type4 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_Type5")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type5> Type5 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Zoom")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type6> Type6 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BPE_Type7")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type7> Type7 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Hue")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type8> Type8 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "BodyOutline")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type9> Type9 { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Fog")]
        [YAXDontSerializeIfNull]
        public List<BPE_Type10> Type10 { get; set; }

        // Reads old XML, which wrapped the fog list in a Type10 element. Delete once no XML saved before the
        // Fog element change is expected to load.
        [YAXSerializeAs("Type10")]
        [YAXDontSerializeIfNull]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public List<BPE_Type10> LegacyType10
        {
            get => null;
            set
            {
                if (value?.Count > 0)
                    Type10 = value;
            }
        }


    }

    [YAXSerializeAs("Blur")]
    public class BPE_Type0
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("Amount")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
    }

    [YAXSerializeAs("WhiteShine")]
    public class BPE_Type1
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("F_04")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
        [YAXAttributeFor("Intensity")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
    }

    [YAXSerializeAs("BPE_Type2")]
    public class BPE_Type2 : IHueAdjustment
    {
        public void AccumulateUsedColors(Xv2ColorAccumulator accumulator) => BpeColors.AccumulateUsedColors(F_28, F_32, F_36, accumulator);

        public Task ApplyHueAdjustment(HueAdjustmentInput input)
        {
            if (BpeColors.TryChangeHue(F_28, F_32, F_36, input, out Xv2Color color))
            {
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_28), this, F_28, color.R));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_32), this, F_32, color.G));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_36), this, F_36, color.B));
                F_28 = color.R;
                F_32 = color.G;
                F_36 = color.B;
            }

            return Task.CompletedTask;
        }

        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("I_04")]
        [YAXSerializeAs("value")]
        public int I_04 { get; set; }
        [YAXAttributeFor("F_08")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("F_20")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("F_24")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_24 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("R")]
        [YAXFormat("0.0###########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("G")]
        [YAXFormat("0.0###########")]
        public float F_32 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("B")]
        [YAXFormat("0.0###########")]
        public float F_36 { get; set; }
        [YAXAttributeFor("F_40")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_40 { get; set; }
        [YAXAttributeFor("F_44")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_44 { get; set; }
        [YAXAttributeFor("F_48")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_48 { get; set; }
    }
    
    [YAXSerializeAs("BPE_Type3")]
    public class BPE_Type3
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("I_04")]
        [YAXSerializeAs("value")]
        public int I_04 { get; set; }
        [YAXAttributeFor("F_08")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("F_20")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
    }

    [YAXSerializeAs("Disorientation")]
    public class BPE_Type4
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("I_04")]
        [YAXSerializeAs("value")]
        public int I_04 { get; set; }
    }

    [YAXSerializeAs("BPE_Type5")]
    public class BPE_Type5
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("F_04")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
        [YAXAttributeFor("F_08")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("F_20")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("F_24")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_24 { get; set; }
        [YAXAttributeFor("F_28")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("F_32")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_32 { get; set; }
        [YAXAttributeFor("F_36")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_36 { get; set; }
        [YAXAttributeFor("F_40")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_40 { get; set; }
        [YAXAttributeFor("F_44")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_44 { get; set; }
    }

    [YAXSerializeAs("Zoom")]
    public class BPE_Type6 : IHueAdjustment
    {
        public void AccumulateUsedColors(Xv2ColorAccumulator accumulator) => BpeColors.AccumulateUsedColors(F_08, F_12, F_16, accumulator);

        public Task ApplyHueAdjustment(HueAdjustmentInput input)
        {
            if (BpeColors.TryChangeHue(F_08, F_12, F_16, input, out Xv2Color color))
            {
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_08), this, F_08, color.R));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_12), this, F_12, color.G));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_16), this, F_16, color.B));
                F_08 = color.R;
                F_12 = color.G;
                F_16 = color.B;
            }

            return Task.CompletedTask;
        }

        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("EffectArea")]
        [YAXSerializeAs("Size")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("R")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("G")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("B")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("A")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("F_24")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_24 { get; set; }
        [YAXAttributeFor("F_28")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("F_32")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_32 { get; set; }
        [YAXAttributeFor("F_36")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_36 { get; set; }
        [YAXAttributeFor("ZoomLevel")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_40 { get; set; }
        [YAXAttributeFor("F_44")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_44 { get; set; }
    }

    [YAXSerializeAs("BPE_Type7")]
    public class BPE_Type7
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("F_04")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
    }

    [YAXSerializeAs("Hue")]
    public class BPE_Type8 : IHueAdjustment
    {
        public void AccumulateUsedColors(Xv2ColorAccumulator accumulator) => BpeColors.AccumulateUsedColors(F_12, F_16, F_20, accumulator);

        public Task ApplyHueAdjustment(HueAdjustmentInput input)
        {
            if (BpeColors.TryChangeHue(F_12, F_16, F_20, input, out Xv2Color color))
            {
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_12), this, F_12, color.R));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_16), this, F_16, color.G));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_20), this, F_20, color.B));
                F_12 = color.R;
                F_16 = color.G;
                F_20 = color.B;
            }

            return Task.CompletedTask;
        }

        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("I_04")]
        [YAXSerializeAs("value")]
        public int I_04 { get; set; }
        [YAXAttributeFor("BlendMode")]
        [YAXSerializeAs("value")]
        public int I_08 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("R")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("G")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("B")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("A")]
        [YAXFormat("0.0###########")]
        public float F_24 { get; set; }
    }

    [YAXSerializeAs("BodyOutline")]
    public class BPE_Type9 : IHueAdjustment
    {
        public void AccumulateUsedColors(Xv2ColorAccumulator accumulator) => BpeColors.AccumulateUsedColors(F_20, F_24, F_28, accumulator);

        public Task ApplyHueAdjustment(HueAdjustmentInput input)
        {
            if (BpeColors.TryChangeHue(F_20, F_24, F_28, input, out Xv2Color color))
            {
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_20), this, F_20, color.R));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_24), this, F_24, color.G));
                input.Undos.Add(new UndoablePropertyGeneric(nameof(F_28), this, F_28, color.B));
                F_20 = color.R;
                F_24 = color.G;
                F_28 = color.B;
            }

            return Task.CompletedTask;
        }

        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("NearFadeDistance")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
        [YAXAttributeFor("FarFadeDistance")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("Transparency")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("R")]
        [YAXFormat("0.0###########")]
        public float F_20 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("G")]
        [YAXFormat("0.0###########")]
        public float F_24 { get; set; }
        [YAXAttributeFor("Color")]
        [YAXSerializeAs("B")]
        [YAXFormat("0.0###########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("F_32")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_32 { get; set; }
    }

    /// <summary>
    /// Depth fog over the whole screen. Colors are ARGB.
    /// </summary>
    [YAXSerializeAs("Fog")]
    public class BPE_Type10
    {
        [YAXAttributeFor("Start_Time")]
        [YAXSerializeAs("value")]
        public int I_00 { get; set; }
        [YAXAttributeFor("F_04")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_04 { get; set; }
        [YAXAttributeFor("F_08")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_08 { get; set; }
        [YAXAttributeFor("F_12")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_12 { get; set; }
        [YAXAttributeFor("F_16")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_16 { get; set; }
        [YAXAttributeFor("FogDistance")]
        [YAXSerializeAs("Near")]
        [YAXFormat("0.0###########")]
        public float FogDistanceNear { get; set; }
        [YAXAttributeFor("FogDistance")]
        [YAXSerializeAs("Far")]
        [YAXFormat("0.0###########")]
        public float FogDistanceFar { get; set; }
        [YAXAttributeFor("F_28")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float F_28 { get; set; }
        [YAXAttributeFor("FogCurve")]
        [YAXSerializeAs("value")]
        [YAXFormat("0.0###########")]
        public float FogCurve { get; set; }
        [YAXAttributeFor("I_36")]
        [YAXSerializeAs("value")]
        public uint I_36 { get; set; }
        [YAXAttributeFor("I_40")]
        [YAXSerializeAs("value")]
        public uint I_40 { get; set; }
        [YAXAttributeFor("FogColor")]
        [YAXSerializeAs("ARGB")]
        public uint FogColor { get; set; }
        [YAXAttributeFor("AddColor")]
        [YAXSerializeAs("ARGB")]
        public uint AddColor { get; set; }
    }

}
