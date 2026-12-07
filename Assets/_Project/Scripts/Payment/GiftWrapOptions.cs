using System;

namespace GemStore.Payment
{
    public enum GiftBoxStyle
    {
        Classic,
        Velvet,
        Wooden
    }

    public enum GiftRibbonColor
    {
        Gold,
        Red,
        White
    }

    public enum GiftMessage
    {
        None,
        HappyBirthday,
        HappyAnniversary,
        Congratulations,
        ThankYou
    }

    /// <summary>The gift-wrap choice for the whole order: box style (adds to the total), ribbon colour and an optional message card.</summary>
    [Serializable]
    public class GiftWrapOptions
    {
        public bool enabled;
        public GiftBoxStyle boxStyle = GiftBoxStyle.Classic;
        public GiftRibbonColor ribbon = GiftRibbonColor.Gold;
        public GiftMessage message = GiftMessage.None;

        /// <summary>Price of the box style alone (Classic is free).</summary>
        public static int BoxPriceFor(GiftBoxStyle style)
        {
            switch (style)
            {
                case GiftBoxStyle.Velvet: return 199;
                case GiftBoxStyle.Wooden: return 399;
                default: return 0;
            }
        }

        public int BoxPrice => BoxPriceFor(boxStyle);

        /// <summary>Added to the cart total: 0 when gift wrap is off.</summary>
        public int GiftPrice => enabled ? BoxPrice : 0;

        public GiftWrapOptions Clone()
        {
            return new GiftWrapOptions { enabled = enabled, boxStyle = boxStyle, ribbon = ribbon, message = message };
        }

        public static string DisplayName(GiftBoxStyle style)
        {
            switch (style)
            {
                case GiftBoxStyle.Velvet: return "Velvet";
                case GiftBoxStyle.Wooden: return "Luxury wooden";
                default: return "Classic";
            }
        }

        public static string DisplayText(GiftMessage message)
        {
            switch (message)
            {
                case GiftMessage.HappyBirthday: return "Happy Birthday";
                case GiftMessage.HappyAnniversary: return "Happy Anniversary";
                case GiftMessage.Congratulations: return "Congratulations";
                case GiftMessage.ThankYou: return "Thank you";
                default: return "No card";
            }
        }
    }
}
