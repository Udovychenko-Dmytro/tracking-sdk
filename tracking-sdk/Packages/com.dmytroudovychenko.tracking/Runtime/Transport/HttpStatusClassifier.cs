namespace DmytroUdovychenko.Tracking
{
    /// <summary>Maps a failed HTTP status code to transient-vs-permanent, shared by both real transports.</summary>
    internal static class HttpStatusClassifier
    {
        private const long CLIENT_ERROR_RANGE_START = 400;
        private const long CLIENT_ERROR_RANGE_END = 499;
        private const long STATUS_REQUEST_TIMEOUT = 408;
        private const long STATUS_TOO_MANY_REQUESTS = 429;

        /// <summary>4xx (except 408/429) is a deterministic rejection — retrying the same payload cannot
        /// help; everything else (5xx, timeouts, transport errors) is worth the retry/backoff budget.</summary>
        public static TransportSendResult ClassifyFailureStatus(long statusCode)
        {
            bool isClientError = statusCode >= CLIENT_ERROR_RANGE_START && statusCode <= CLIENT_ERROR_RANGE_END;
            if (isClientError && statusCode != STATUS_REQUEST_TIMEOUT && statusCode != STATUS_TOO_MANY_REQUESTS)
            {
                return TransportSendResult.PermanentFailure;
            }
            return TransportSendResult.TransientFailure;
        }
    }
}
