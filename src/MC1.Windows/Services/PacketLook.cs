using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using MeshCore;

namespace MC1.Windows.Services;

/// <summary>Name, colour and symbol of each kind of packet, the same in the RX log and on the Live Map.</summary>
public static class PacketLook
{
    /// <summary>In the order they're listed in filters.</summary>
    public static readonly IReadOnlyList<PayloadType> All =
    [
        PayloadType.GroupText, PayloadType.TextMessage, PayloadType.GroupData, PayloadType.Advert, PayloadType.Ack, PayloadType.Path, PayloadType.Trace,
        PayloadType.Request, PayloadType.Response, PayloadType.AnonRequest, PayloadType.Control, PayloadType.Multipart, PayloadType.RawCustom, PayloadType.Unknown,
    ];

    public static string Name(PayloadType t) => t switch
    {
        PayloadType.GroupText => L.T("Channel message"),
        PayloadType.TextMessage => L.T("Direct message"),
        PayloadType.GroupData => L.T("Channel data"),
        PayloadType.Advert => L.T("Advert"),
        PayloadType.Ack => L.T("ACK"),
        PayloadType.Path => L.T("Path"),
        PayloadType.Trace => L.T("Trace"),
        PayloadType.Request => L.T("Request"),
        PayloadType.Response => L.T("Response"),
        PayloadType.AnonRequest => L.T("Anonymous request"),
        PayloadType.Control => L.T("Control"),
        PayloadType.Multipart => L.T("Multipart"),
        PayloadType.RawCustom => L.T("Custom"),
        _ => L.T("Unknown"),
    };

    /// <summary>For light and for dark surroundings.</summary>
    private static (uint Light, uint Dark) Colors(PayloadType t) => t switch
    {
        PayloadType.Ack => (0xA47A16, 0xF3B91F),
        PayloadType.Advert => (0xE03672, 0xF0608F),
        PayloadType.AnonRequest => (0x4D72FF, 0xB4BAEE),
        PayloadType.Control => (0x5074B4, 0x97ADCF),
        PayloadType.TextMessage => (0x7C7B22, 0xEDEA4A),
        PayloadType.GroupData => (0x1E8F73, 0x1AC999),
        PayloadType.GroupText => (0x2F7D4C, 0x86F4BA),
        PayloadType.Multipart => (0x7C7199, 0xB5ADCB),
        PayloadType.Path => (0xB44D32, 0xF0805F),
        PayloadType.RawCustom => (0x6B7682, 0xA3AEB9),
        PayloadType.Request => (0x3C58FD, 0x9089FB),
        PayloadType.Response => (0x2374BE, 0x5FB0FF),
        PayloadType.Trace => (0xD9485A, 0xFF7484),
        _ => (0x73699B, 0xACA7B8),
    };

    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static Color Color(PayloadType t, bool? dark = null) => Avalonia.Media.Color.FromUInt32(0xFF000000 | ((dark ?? IsDark) ? Colors(t).Dark : Colors(t).Light));

    public static string Hex(PayloadType t) => $"#{((IsDark ? Colors(t).Dark : Colors(t).Light)):X6}";

    public static string IconKey(PayloadType t) => t switch
    {
        PayloadType.GroupText => "Icon.Forum",
        PayloadType.TextMessage => "Icon.MessageText",
        PayloadType.GroupData => "Icon.CodeBraces",
        PayloadType.Advert => "Icon.Bullhorn",
        PayloadType.Ack => "Icon.EmailCheck",
        PayloadType.Path => "Icon.Routes",
        PayloadType.Trace => "Icon.TransitConnectionVariant",
        PayloadType.Request => "Icon.ArrowUp",
        PayloadType.Response => "Icon.ArrowDown",
        PayloadType.AnonRequest => "Icon.Login",
        PayloadType.Control => "Icon.Tune",
        PayloadType.Multipart => "Icon.Layers",
        PayloadType.RawCustom => "Icon.Wrench",
        _ => "Icon.HelpCircleOutline",
    };
}
