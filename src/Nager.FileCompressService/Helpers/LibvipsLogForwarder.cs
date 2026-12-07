using NetVips;

namespace Nager.FileCompressService.Helpers
{
    /// <summary>
    /// Forwards the messages libvips writes to stderr (e.g. warnings about damaged images) to the application log.
    /// </summary>
    public static class LibvipsLogForwarder
    {
        private const string LogDomain = "VIPS";

        // Keep a reference, the native side only holds a function pointer to this delegate
        private static Log.LogDelegate? _logDelegate;
        private static uint _handlerId;

        /// <summary>
        /// Starts forwarding libvips warnings and errors to <paramref name="logger"/>
        /// (informational messages like thread pool statistics are dropped).
        /// </summary>
        /// <param name="logger">The target logger.</param>
        public static void Forward(ILogger logger)
        {
            if (_logDelegate is not null)
            {
                Log.RemoveLogHandler(LogDomain, _handlerId);
            }

            _logDelegate = (logDomain, logLevel, message) =>
            {
                // Errors are also reported as exception of the failing operation, the messages are additional details
                var level = logLevel.HasFlag(Enums.LogLevelFlags.Error) || logLevel.HasFlag(Enums.LogLevelFlags.Critical)
                    ? LogLevel.Warning
                    : LogLevel.Debug;

                logger.Log(level, "libvips {LogLevel}: {Message}", logLevel, message);
            };

            _handlerId = Log.SetLogHandler(
                LogDomain,
                Enums.LogLevelFlags.Error | Enums.LogLevelFlags.Critical | Enums.LogLevelFlags.Warning,
                _logDelegate);
        }
    }
}
