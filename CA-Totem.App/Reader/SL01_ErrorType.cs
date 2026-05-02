namespace CA_Totem.App.Reader
{
    public enum SL01_ErrorType
    {
        None,
        NotConnected,
        Timeout,
        InvalidResponse,
        Nak,
        XorMismatch,
        IoError,
        ParameterReadOnly,
        ParameterOutOfRange,
        InvalidParameterIndex
    }
}
