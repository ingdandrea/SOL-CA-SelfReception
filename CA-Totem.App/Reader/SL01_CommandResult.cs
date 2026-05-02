namespace CA_Totem.App.Reader
{
    public sealed class SL01_CommandResult
    {
        public bool Success { get; }
        public string? ErrorMessage { get; }
        public Exception? Exception { get; }
        public SL01_ErrorType ErrorType { get; }
        public byte[]? ResponsePayload { get; }

        private SL01_CommandResult(
            bool success,
            SL01_ErrorType errorType = SL01_ErrorType.None,
            string? errorMessage = null,
            Exception? exception = null,
            byte[]? responsePayload = null)
        {
            Success = success;
            ErrorType = errorType;
            ErrorMessage = errorMessage;
            Exception = exception;
            ResponsePayload = responsePayload;
        }

        public static SL01_CommandResult Ok(byte[] payload) =>
            new(true, SL01_ErrorType.None, null, null, payload);

        public static SL01_CommandResult Fail(
            SL01_ErrorType errorType,
            string message,
            Exception? exception = null) =>
            new(false, errorType, message, exception);

        public static SL01_CommandResult Fail(
            SL01_ErrorType errorType,
            string message,
            byte[]? responsePayload) =>
            new(false, errorType, message, null, responsePayload);
    }
}
