using System;
using System.IO;
using SharedMeta.Core.Logging;

namespace SharedMeta.Client
{
    /// <summary>
    /// Resolves a platform-appropriate directory for <see cref="FileOfflineStorage"/> that is
    /// excluded from cloud backups (iCloud Backup, Android Auto Backup) so an ephemeral
    /// <c>ClientInstanceId</c> and WAL are never copied across devices.
    /// </summary>
    public static class OfflineStoragePath
    {
        /// <summary>
        /// Returns a non-backed-up local directory for offline WAL and checkpoints:
        /// <list type="bullet">
        ///   <item>Unity iOS: <c>persistentDataPath/{subFolder}</c> marked with <c>Device.SetNoBackupFlag</c>.</item>
        ///   <item>Unity Android: <c>Context.getNoBackupFilesDir()/{subFolder}</c> via <c>AndroidJavaObject</c> (falls back to <c>persistentDataPath</c> with a warning if unavailable).</item>
        ///   <item>Unity WebGL: throws <see cref="PlatformNotSupportedException"/> (<see cref="FileOfflineStorage"/> does not persist across page reloads without <c>FS.syncfs</c>).</item>
        ///   <item>Desktop / .NET: <c>LocalApplicationData/{appName}/{subFolder}</c>.</item>
        /// </list>
        /// </summary>
        public static string GetDefaultDirectory(string appName = "SharedMeta", string subFolder = "offline-wal")
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            throw new PlatformNotSupportedException(
                "FileOfflineStorage is not supported on WebGL (synchronous file writes do not survive page reload without FS.syncfs). " +
                "Leave OfflineQueueOptions.Storage null on WebGL or supply a custom IOfflineStorage.");
#elif UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new UnityEngine.AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<UnityEngine.AndroidJavaObject>("currentActivity");
                using var noBackupDir = activity.Call<UnityEngine.AndroidJavaObject>("getNoBackupFilesDir");
                var basePath = noBackupDir.Call<string>("getAbsolutePath");
                var dir = Path.Combine(basePath, subFolder);
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch (Exception ex)
            {
                MetaLog.Warning($"[OfflineStoragePath] Android getNoBackupFilesDir() failed ({ex.Message}); falling back to persistentDataPath.");
                var fallback = Path.Combine(UnityEngine.Application.persistentDataPath, subFolder);
                Directory.CreateDirectory(fallback);
                return fallback;
            }
#elif UNITY_IOS && !UNITY_EDITOR
            var iosDir = Path.Combine(UnityEngine.Application.persistentDataPath, subFolder);
            Directory.CreateDirectory(iosDir);
            UnityEngine.iOS.Device.SetNoBackupFlag(iosDir);
            return iosDir;
#elif UNITY_5_3_OR_NEWER
            var unityDir = Path.Combine(UnityEngine.Application.persistentDataPath, subFolder);
            Directory.CreateDirectory(unityDir);
            return unityDir;
#else
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData)) localAppData = AppContext.BaseDirectory;
            var dir = Path.Combine(localAppData, appName, subFolder);
            Directory.CreateDirectory(dir);
            return dir;
#endif
        }
    }
}
