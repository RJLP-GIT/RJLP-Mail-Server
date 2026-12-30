using System.Text;

namespace RJLP.MailServer.Mapi;

/// <summary>Property types (MS-OXCDATA 2.11.1).</summary>
public static class PropType
{
    public const int Unspecified = 0, Int16 = 0x02, Int32 = 0x03, Float = 0x04, Double = 0x05, Currency = 0x06,
        AppTime = 0x07, Error = 0x0A, Boolean = 0x0B, Object = 0x0D, Int64 = 0x14, String8 = 0x1E, Unicode = 0x1F,
        Time = 0x40, Guid = 0x48, ServerId = 0xFB, Restriction = 0xFD, RuleAction = 0xFE, Binary = 0x102, Multiple = 0x1000;
}

/// <summary>A rule's condition and actions, already in the form they are sent in.</summary>
public sealed record RuleCondition(byte[] Data);
/// <inheritdoc cref="RuleCondition"/>
public sealed record RuleActions(byte[] Data);

/// <summary>Error codes returned to Outlook.</summary>
public static class MapiError
{
    public const uint Success = 0,
        Failed = 0x80004005, NotSupported = 0x80040102, NotFound = 0x8004010F, UnknownUser = 0x000003EB,
        NullObject = 0x000004B9, NoAccess = 0x80070005, TooBig = 0x80040305, TooComplex = 0x80040117,
        NotEnoughMemory = 0x8007000E, InvalidParameter = 0x80070057, DestinationNullObject = 0x00000503,
        DuplicateName = 0x80040604;
}

/// <summary>
/// Reads and writes property values. In memory a value is a short, int, long, bool, double, string, DateTime,
/// Guid, byte[], or an array of strings or byte arrays.
/// </summary>
public static class PropValue
{
    /// <summary>The type a value is sent as when the client does not name one.</summary>
    public static int TypeOf(object value) => value switch
    {
        short => PropType.Int16,
        int => PropType.Int32,
        long => PropType.Int64,
        bool => PropType.Boolean,
        double => PropType.Double,
        string => PropType.Unicode,
        DateTime => PropType.Time,
        System.Guid => PropType.Guid,
        byte[] => PropType.Binary,
        string[] => PropType.Multiple | PropType.Unicode,
        byte[][] => PropType.Multiple | PropType.Binary,
        RuleCondition => PropType.Restriction,
        RuleActions => PropType.RuleAction,
        _ => throw new ArgumentException("Not a property value.")
    };

    /// <summary>Whether a value can be sent as the type asked for.</summary>
    public static bool Fits(object value, int type) =>
        type == PropType.Unspecified || type == TypeOf(value) || type == PropType.String8 && value is string ||
        type == (PropType.Multiple | PropType.String8) && value is string[] ||
        type == PropType.Object && value is byte[];

    /// <param name="wide">True for the address book, which counts bytes and items with four bytes instead of two.</param>
    public static void Write(MapiWriter w, int type, object value, bool wide = false)
    {
        switch (type)
        {
            case PropType.Int16: w.U16((short)value); break;
            case PropType.Int32 or PropType.Error: w.U32(unchecked((uint)Convert.ToInt32(value))); break;
            case PropType.Boolean: w.Bool((bool)value); break;
            case PropType.Int64 or PropType.Currency: w.U64(unchecked((ulong)Convert.ToInt64(value))); break;
            case PropType.Double or PropType.AppTime: w.U64(unchecked((ulong)BitConverter.DoubleToInt64Bits((double)value))); break;
            case PropType.Time: w.U64(FileTime((DateTime)value)); break;
            case PropType.Unicode: w.Unicode((string)value); break;
            case PropType.String8: w.Bytes(Encoding.UTF8.GetBytes((string)value)).U8(0); break;
            case PropType.Guid: w.Guid((System.Guid)value); break;
            case PropType.Binary or PropType.ServerId or PropType.Object:
                var bytes = (byte[])value;
                if (wide) w.U32((uint)bytes.Length);
                else w.U16(Math.Min(bytes.Length, ushort.MaxValue));
                w.Bytes(wide ? bytes : bytes.AsSpan(0, Math.Min(bytes.Length, ushort.MaxValue)));
                break;
            case PropType.Multiple | PropType.Unicode or PropType.Multiple | PropType.String8:
                var strings = (string[])value;
                w.U32((uint)strings.Length);
                foreach (var s in strings) Write(w, type & ~PropType.Multiple, s, wide);
                break;
            case PropType.Multiple | PropType.Binary:
                var list = (byte[][])value;
                w.U32((uint)list.Length);
                foreach (var b in list) Write(w, PropType.Binary, b, wide);
                break;
            case PropType.Restriction: w.Bytes(((RuleCondition)value).Data); break;
            case PropType.RuleAction: w.Bytes(((RuleActions)value).Data); break;
            default: throw new InvalidDataException($"Property type {type:X4} is not supported.");
        }
    }

    public static object Read(MapiReader r, int type)
    {
        if ((type & PropType.Multiple) != 0)
        {
            var count = r.U32();
            if (count > 10000) throw new InvalidDataException("Too many values.");
            var items = new object[count];
            for (var i = 0; i < count; i++) items[i] = Read(r, type & ~PropType.Multiple);
            return items.All(i => i is string) ? items.Cast<string>().ToArray()
                : items.All(i => i is byte[]) ? items.Cast<byte[]>().ToArray() : items;
        }
        return type switch
        {
            PropType.Int16 => (short)r.U16(),
            PropType.Int32 or PropType.Error or PropType.Float => unchecked((int)r.U32()),
            PropType.Boolean => r.U8() != 0,
            PropType.Int64 or PropType.Currency => unchecked((long)r.U64()),
            PropType.Double or PropType.AppTime => BitConverter.Int64BitsToDouble(unchecked((long)r.U64())),
            PropType.Time => FromFileTime(r.U64()),
            PropType.Unicode => r.Unicode(),
            PropType.String8 => r.Ascii(),
            PropType.Guid => r.Guid(),
            PropType.Binary or PropType.ServerId or PropType.Object => r.Bytes(r.U16()),
            _ => throw new InvalidDataException($"Property type {type:X4} is not supported.")
        };
    }

    public static ulong FileTime(DateTime time) => time.Year <= 1601 ? 0 : (ulong)time.ToFileTimeUtc();

    public static DateTime FromFileTime(ulong value) =>
        value == 0 || value > (ulong)DateTime.MaxValue.ToFileTimeUtc() ? DateTime.MinValue : DateTime.FromFileTimeUtc((long)value);
}

/// <summary>Anything with properties: the store, a folder, a message, an attachment.</summary>
public interface IPropertyObject
{
    /// <summary>The value of a property by its id, or null if the object has none.</summary>
    object? Get(int id);
    /// <summary>The ids of every property the object has.</summary>
    IEnumerable<int> Ids { get; }
}

/// <summary>A plain set of properties.</summary>
public class PropertyBag : IPropertyObject
{
    private readonly Dictionary<int, object> _values = [];
    public object? Get(int id) => _values.GetValueOrDefault(id);
    public IEnumerable<int> Ids => _values.Keys;
    public bool Has(int id) => _values.ContainsKey(id);
    public object? this[int id]
    {
        set
        {
            if (value is null) _values.Remove(id);
            else _values[id] = value;
        }
    }
}

/// <summary>Property ids (MS-OXPROPS), without their types.</summary>
public static class Pid
{
    public const int AttachmentHidden = 0x7FFE, AttachmentFlags = 0x7FFD, ContactPhoto = 0x7FFF, ExceptionReplaceTime = 0x7FF9,
        ExceptionStartTime = 0x7FFB, ExceptionEndTime = 0x7FFC;
    public const int Importance = 0x0017, MessageClass = 0x001A, Priority = 0x0026, Sensitivity = 0x0036,
        Subject = 0x0037, ClientSubmitTime = 0x0039, SubjectPrefix = 0x003D, SentRepresentingEntryId = 0x0041,
        SentRepresentingName = 0x0042, SentRepresentingAddressType = 0x0064, SentRepresentingEmail = 0x0065,
        ConversationTopic = 0x0070, ConversationIndex = 0x0071, TransportHeaders = 0x007D,
        RecipientType = 0x0C15, SenderEntryId = 0x0C19, SenderName = 0x0C1A, SenderAddressType = 0x0C1E,
        SenderEmail = 0x0C1F,
        DeleteAfterSubmit = 0x0E01, DisplayBcc = 0x0E02, DisplayCc = 0x0E03, DisplayTo = 0x0E04,
        MessageDeliveryTime = 0x0E06, MessageFlags = 0x0E07, MessageSize = 0x0E08, ParentEntryId = 0x0E09,
        Responsibility = 0x0E0F, MessageStatus = 0x0E17, HasAttachments = 0x0E1B, NormalizedSubject = 0x0E1D,
        AttachSize = 0x0E20, AttachNumber = 0x0E21, Read = 0x0E69,
        Access = 0x0FF4, RowType = 0x0FF5, InstanceKey = 0x0FF6, AccessLevel = 0x0FF7, RecordKey = 0x0FF9,
        StoreRecordKey = 0x0FFA, StoreEntryId = 0x0FFB, ObjectType = 0x0FFE, EntryId = 0x0FFF,
        Body = 0x1000, RtfCompressed = 0x1009, RtfInSync = 0x0E1F, Html = 0x1013, NativeBody = 0x1016, InternetMessageId = 0x1035,
        IconIndex = 0x1080, FlagStatus = 0x1090, AttributeHidden = 0x10F4,
        RowId = 0x3000, DisplayName = 0x3001, AddressType = 0x3002, EmailAddress = 0x3003, Comment = 0x3004,
        Depth = 0x3005, CreationTime = 0x3007, LastModificationTime = 0x3008, SearchKey = 0x300B,
        StoreSupportMask = 0x340D, StoreState = 0x340E, ValidFolderMask = 0x35DF, IpmSubtreeEntryId = 0x35E0,
        IpmOutboxEntryId = 0x35E2, IpmWastebasketEntryId = 0x35E3, IpmSentMailEntryId = 0x35E4,
        FolderType = 0x3601, ContentCount = 0x3602, ContentUnread = 0x3603, Subfolders = 0x360A,
        ContainerClass = 0x3613, DraftsEntryId = 0x36D7, AssociatedContentCount = 0x3617,
        AttachData = 0x3701, AttachExtension = 0x3703, AttachFilename = 0x3704, AttachMethod = 0x3705,
        AttachLongFilename = 0x3707, RenderingPosition = 0x370B, AttachMimeTag = 0x370E, AttachContentId = 0x3712,
        AttachFlags = 0x3714, DisplayType = 0x3900, SmtpAddress = 0x39FE, AddressBookDisplayNamePrintable = 0x39FF,
        SendRichInfo = 0x3A40, Account = 0x3A00, TransmittableDisplayName = 0x3A20,
        GivenName = 0x3A06, BusinessPhone = 0x3A08, CompanyName = 0x3A16, JobTitle = 0x3A17, DepartmentName = 0x3A18,
        OfficeLocation = 0x3A19, MobilePhone = 0x3A1C, Surname = 0x3A11,
        InternetCodepage = 0x3FDE, MessageLocale = 0x3FF1, MessageCodepage = 0x3FFD,
        SenderSmtp = 0x5D01, SentRepresentingSmtp = 0x5D02,
        SourceKey = 0x65E0, ParentSourceKey = 0x65E1, ChangeKey = 0x65E2, PredecessorChangeList = 0x65E3,
        UserEntryId = 0x6619, MailboxOwnerEntryId = 0x661B, MailboxOwnerName = 0x661C, OutOfOfficeState = 0x661D,
        Rights = 0x6639, FolderId = 0x6748, ParentFolderId = 0x6749, Mid = 0x674A, InstId = 0x674D,
        InstanceNum = 0x674E, MaxSubmitMessageSize = 0x666D, ProhibitSendQuota = 0x666E,
        TemplateId = 0x3902, ContainerFlags = 0x3600, AddressBookContainerId = 0xFFFD, AddressBookIsMaster = 0xFFFB,
        AddressBookObjectDn = 0x803C;
}
