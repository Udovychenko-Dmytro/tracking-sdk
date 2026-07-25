namespace DmytroUdovychenko.Tracking
{
    /// <summary>Low-level result of the HTTP exchange (the WebGL <see cref="IWebRequestSender"/> seam):
    /// what the transport got back, before any receiver-specific acknowledgement is parsed.</summary>
    public readonly struct WebRequestResult
    {
        public WebRequestResult(TransportSendResult classification, int httpStatus, string responseBody)
        {
            Classification = classification;
            HttpStatus = httpStatus;
            ResponseBody = responseBody;
        }

        /// <summary>Existing classification enum, unchanged.</summary>
        public TransportSendResult Classification { get; }

        /// <summary>HTTP status code; 0 when no response was received.</summary>
        public int HttpStatus { get; }

        /// <summary>Raw response body; may be null or empty.</summary>
        public string ResponseBody { get; }
    }
}
