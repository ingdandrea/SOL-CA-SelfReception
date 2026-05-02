namespace CA_Totem.App.Reader
{
    public static class ProtocolConstants
    {
        public const byte SOH = 0x01;  // Start Of Heading
        public const byte STX = 0x02;  // Start of Text
        public const byte ETX = 0x03;  // End of Text
        public const byte EOT = 0x04;  // End Of Transmission
        public const byte ACK = 0x06;  // Acknowledged
        public const byte CR  = 0x0D;  // Carriage Return
        public const byte NAK = 0x15;  // Not Acknowledged
        public const byte ESC = 0x1B;  // Escape

        // Comandi
        public const byte CMD_READ              = 0x05;
        public const byte CMD_READ_CONFIRM      = 0x08;
        public const byte CMD_REBOOT            = 0x30;
        public const byte CMD_UPDATE_FW         = 0x33;
        public const byte CMD_GET_FW_VERSION    = 0x34;
        public const byte CMD_GET_PARAMS        = 0xF0;
        public const byte CMD_WRITE_PARAM       = 0xF1;
        public const byte CMD_SAVE_PARAMS       = 0xF2;
        public const byte CMD_RESET_PARAMS      = 0xF3;
        public const byte CMD_GET_PARAMS_RAW    = 0xF4;
    }
}
