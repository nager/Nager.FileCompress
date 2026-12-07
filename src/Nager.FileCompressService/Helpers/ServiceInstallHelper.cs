namespace Nager.FileCompressService.Helpers
{
    /// <summary>
    /// Builds the <c>sc.exe</c> argument lists used by the <c>/install</c> and <c>/uninstall</c> command line options.
    /// </summary>
    /// <remarks>
    /// The arguments are meant for <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>,
    /// which takes care of the command line escaping.
    /// </remarks>
    public static class ServiceInstallHelper
    {
        /// <summary>
        /// Builds the arguments to register the service with automatic start.
        /// </summary>
        /// <param name="serviceName">The internal service name.</param>
        /// <param name="exePath">The absolute path of the service executable.</param>
        /// <returns>The arguments for <c>sc.exe</c>.</returns>
        /// <remarks>
        /// The executable path is stored with surrounding quotes. Without them, Windows would try
        /// e.g. <c>C:\Program.exe</c> first for a path like <c>C:\Program Files\...</c> (unquoted service path, CWE-428).
        /// </remarks>
        public static string[] BuildCreateArguments(string serviceName, string exePath)
        {
            return
            [
                "create",
                serviceName,
                "binPath=",
                QuoteBinaryPath(exePath),
                "start=",
                "auto"
            ];
        }

        /// <summary>
        /// Builds the arguments to start the service.
        /// </summary>
        public static string[] BuildStartArguments(string serviceName) => ["start", serviceName];

        /// <summary>
        /// Builds the arguments to stop the service.
        /// </summary>
        public static string[] BuildStopArguments(string serviceName) => ["stop", serviceName];

        /// <summary>
        /// Builds the arguments to delete the service.
        /// </summary>
        public static string[] BuildDeleteArguments(string serviceName) => ["delete", serviceName];

        /// <summary>
        /// Wraps the binary path in quotes so the Service Control Manager does not split it at spaces.
        /// </summary>
        public static string QuoteBinaryPath(string exePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(exePath);

            var trimmed = exePath.Trim().Trim('"');
            return $"\"{trimmed}\"";
        }
    }
}
