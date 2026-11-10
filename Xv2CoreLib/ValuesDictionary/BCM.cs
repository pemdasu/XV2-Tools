using System.Collections.Generic;
using System.Linq;
using Xv2CoreLib.BAC;

namespace Xv2CoreLib.ValuesDictionary
{
    public static class BCM
    {
        // BCM_Entry.OpponentSize, low 4 bits.
        public static Dictionary<uint, string> OpponentSize { get; private set; } = new Dictionary<uint, string>()
        {
            { 0x0, "All sizes" },
            { 0x2, "Small characters" },
            { 0x4, "Default size" },
            { 0x5, "Medium" },
            { 0x6, "Medium Large" },
            { 0x7, "Large" },
            { 0x8, "Great Ape" }
        };

        // Named values only work when the matching BAC BcmCallback cancel bit is set.
        private static readonly Dictionary<uint, BAC_Type7.BcmCallbackFlagsEnum> MoveCategoryCallbacks = new Dictionary<uint, BAC_Type7.BcmCallbackFlagsEnum>()
        {
            { 1, BAC_Type7.BcmCallbackFlagsEnum.Combos },
            { 2, BAC_Type7.BcmCallbackFlagsEnum.Supers },
            { 3, BAC_Type7.BcmCallbackFlagsEnum.UltimatesAndEvasives },
            { 4, BAC_Type7.BcmCallbackFlagsEnum.UltimatesAndEvasives },
            { 7, BAC_Type7.BcmCallbackFlagsEnum.ZVanish },
            { 8, BAC_Type7.BcmCallbackFlagsEnum.KiBlasts },
            { 9, BAC_Type7.BcmCallbackFlagsEnum.BackHits },
            { 10, BAC_Type7.BcmCallbackFlagsEnum.Combos },
            { 11, BAC_Type7.BcmCallbackFlagsEnum.UltimatesAndEvasives }
        };

        public static Dictionary<uint, string> MoveCategory { get; private set; } = Enumerable.Range(0, 13).Select(value => (uint)value).ToDictionary(
            category => category,
            category => MoveCategoryCallbacks.TryGetValue(category, out var flag) ? $"{category}: {flag} (BcmCallback 0x{(uint)flag:X})" : category.ToString());

        public static Dictionary<uint, string> CharacterCondition { get; private set; } = new Dictionary<uint, string>()
        {
            { 0, "None / Default" },
            { 1, "Custom Character (CAC)" },
            { 2, "Human Male (HUM)" },
            { 3, "Human Female (HUF)" },
            { 4, "Saiyan Male (SYM)" },
            { 5, "Saiyan Female (SYF)" },
            { 6, "Namekian (NMC)" },
            { 7, "Frieza Race (FRI)" },
            { 8, "Majin Male (MAM)" },
            { 9, "Majin Female (MAF)" }
        };
    }
}
