namespace CA_Totem.App.Reader
{
    public sealed class SL01_ConnectionResult
    {
        public bool Success { get; }
        public string? ErrorMessage { get; }
        public Exception? Exception { get; }

        private SL01_ConnectionResult(bool success, string? errorMessage = null, Exception? exception = null)
        {
            Success = success;
            ErrorMessage = errorMessage;
            Exception = exception;
        }

        public static SL01_ConnectionResult Ok() => new(true);
        public static SL01_ConnectionResult Fail(string message, Exception? ex = null) => new(false, message, ex);
    }
}
