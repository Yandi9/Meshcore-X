//! Command, reply and packet codes.

macro_rules! codes {
    ($(#[$m:meta])* $name:ident { $($(#[$vm:meta])* $v:ident = $n:expr),+ $(,)? }) => {
        $(#[$m])*
        #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
        #[repr(u8)]
        pub enum $name { $($(#[$vm])* $v = $n),+ }
        impl $name {
            pub const ALL: &'static [Self] = &[$(Self::$v),+];
            pub fn from_byte(b: u8) -> Option<Self> {
                match b { $($n => Some(Self::$v),)+ _ => None }
            }
        }
    };
}

codes!(
    /// Commands the app sends to the companion radio.
    Command {
        AppStart = 0x01, SendMessage = 0x02, SendChannelMessage = 0x03, GetContacts = 0x04, GetTime = 0x05, SetTime = 0x06,
        SendAdvertisement = 0x07, SetName = 0x08, UpdateContact = 0x09, GetMessage = 0x0A, SetRadio = 0x0B, SetTxPower = 0x0C,
        ResetPath = 0x0D, SetCoordinates = 0x0E, RemoveContact = 0x0F, ShareContact = 0x10, ExportContact = 0x11,
        ImportContact = 0x12, Reboot = 0x13, GetBattery = 0x14, SetTuning = 0x15, DeviceQuery = 0x16, ExportPrivateKey = 0x17,
        ImportPrivateKey = 0x18, SendRawData = 0x19, SendLogin = 0x1A, SendStatusRequest = 0x1B, HasConnection = 0x1C,
        SendLogout = 0x1D, GetContactByKey = 0x1E, GetChannel = 0x1F, SetChannel = 0x20, SignStart = 0x21, SignData = 0x22,
        SignFinish = 0x23, SendTrace = 0x24, SetDevicePin = 0x25, SetOtherParams = 0x26, GetSelfTelemetry = 0x27,
        GetCustomVars = 0x28, SetCustomVar = 0x29, GetAdvertPath = 0x2A, GetTuningParams = 0x2B, BinaryRequest = 0x32,
        FactoryReset = 0x33, PathDiscovery = 0x34, SetFloodScope = 0x36, SendControlData = 0x37, GetStats = 0x38,
        SendAnonReq = 0x39, SetAutoAddConfig = 0x3A, GetAutoAddConfig = 0x3B, GetRepeatFreq = 0x3C, SetPathHashMode = 0x3D,
        SendChannelData = 0x3E, SetDefaultFloodScope = 0x3F, GetDefaultFloodScope = 0x40, SendRawPacket = 0x41,
        /// Runs a command line on the connected radio (firmware 1.18, protocol 14).
        RunCliCommand = 0x42,
    }
);

codes!(
    /// Replies (below 0x80) and things the radio reports by itself.
    Response {
        Ok = 0x00, Error = 0x01, ContactStart = 0x02, Contact = 0x03, ContactEnd = 0x04, SelfInfo = 0x05, MessageSent = 0x06,
        ContactMessage = 0x07, ChannelMessage = 0x08, CurrentTime = 0x09, NoMoreMessages = 0x0A, ContactUri = 0x0B, Battery = 0x0C,
        DeviceInfo = 0x0D, PrivateKey = 0x0E, Disabled = 0x0F, ContactMessageV3 = 0x10, ChannelMessageV3 = 0x11, ChannelInfo = 0x12,
        SignStart = 0x13, Signature = 0x14, CustomVars = 0x15, AdvertPath = 0x16, TuningParams = 0x17, Stats = 0x18,
        AutoAddConfig = 0x19, AllowedRepeatFreq = 0x1A, ChannelData = 0x1B, DefaultFloodScope = 0x1C, CliReply = 0x1D,
        Advertisement = 0x80, PathUpdate = 0x81, Ack = 0x82, MessagesWaiting = 0x83, RawData = 0x84, LoginSuccess = 0x85,
        LoginFailed = 0x86, Status = 0x87, LogData = 0x88, TraceData = 0x89, NewAdvertisement = 0x8A, Telemetry = 0x8B,
        Binary = 0x8C, PathDiscovery = 0x8D, ControlData = 0x8E, ContactDeleted = 0x8F, ContactsFull = 0x90,
    }
);

codes!(
    /// Requests to a remote node, answered with [`Response::Binary`].
    BinaryRequest { Status = 1, KeepAlive = 2, Telemetry = 3, Mma = 4, Acl = 5, Neighbours = 6, OwnerInfo = 7 }
);

codes!(AnonRequest { Regions = 1, Owner = 2, Basic = 3 });

codes!(
    /// What a text message carries.
    TextType {
        Plain = 0,
        /// A command for (or reply from) a repeater, room or sensor.
        CliData = 1,
        /// Written by someone else: a room post, which starts with its author's key.
        Signed = 2,
        /// A command for another companion radio (firmware 1.18).
        CliCommand = 3,
    }
);

codes!(
    /// Why the radio refused a command.
    ErrorCode { UnsupportedCommand = 1, NotFound = 2, TableFull = 3, BadState = 4, FileIo = 5, IllegalArgument = 6 }
);

codes!(ContactType { Chat = 1, Repeater = 2, Room = 3, Sensor = 4 });

codes!(
    /// How a packet travels.
    RouteType { TcFlood = 0, Flood = 1, Direct = 2, TcDirect = 3 }
);

impl RouteType {
    /// Region scoped packets start with a transport code.
    pub fn has_transport_code(self) -> bool {
        matches!(self, Self::TcFlood | Self::TcDirect)
    }
    pub fn is_flood(self) -> bool {
        matches!(self, Self::Flood | Self::TcFlood)
    }
    pub fn name(self) -> &'static str {
        match self {
            Self::TcFlood => "TC_FLOOD",
            Self::Flood => "FLOOD",
            Self::Direct => "DIRECT",
            Self::TcDirect => "TC_DIRECT",
        }
    }
}

codes!(
    /// What a packet carries over the air.
    PayloadType {
        Request = 0, Response = 1, TextMessage = 2, Ack = 3, Advert = 4, GroupText = 5, GroupData = 6, AnonRequest = 7, Path = 8,
        Trace = 9, Multipart = 10, Control = 11, RawCustom = 15, Unknown = 255,
    }
);

impl PayloadType {
    pub fn from_bits(bits: u8) -> Self {
        Self::from_byte(bits).unwrap_or(Self::Unknown)
    }
    pub fn name(self) -> &'static str {
        match self {
            Self::Request => "REQUEST",
            Self::Response => "RESPONSE",
            Self::TextMessage => "TEXT_MSG",
            Self::Ack => "ACK",
            Self::Advert => "ADVERT",
            Self::GroupText => "GROUP_TEXT",
            Self::GroupData => "GROUP_DATA",
            Self::AnonRequest => "ANON_REQ",
            Self::Path => "PATH",
            Self::Trace => "TRACE",
            Self::Multipart => "MULTIPART",
            Self::Control => "CONTROL",
            Self::RawCustom => "RAW_CUSTOM",
            Self::Unknown => "UNKNOWN",
        }
    }
}
