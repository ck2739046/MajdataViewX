#nullable enable
#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEngine;

namespace MajdataViewX.Editor
{
    /// <summary>
    /// Windows 构建完成后：先删掉播放器用不到的 ARM64 插件目录，再把产物目录（不含 IL2CPP 备份目录）复制到本机配置的目录。
    /// 复制失败只在控制台和弹窗里提示，不会影响构建本身的结果。
    /// </summary>
    internal static class WindowsBuildPostprocess
    {
        /// <summary>发布目录配置文件，相对项目根目录；UserSettings 已被 .gitignore 忽略。</summary>
        private const string PublishDirectorySettingsFile = "UserSettings/BuildPublishTarget.txt";

        /// <summary>
        /// Unity 在 IL2CPP 构建时生成的备份目录后缀（完整名字形如「产品名_BackUpThisFolder_ButDontShipItWithYourGame」），
        /// 只用于排查构建问题，不随构建产物复制到发布目录。
        /// </summary>
        private const string Il2CppBackupDirectorySuffix = "_BackUpThisFolder_ButDontShipItWithYourGame";

        /// <summary>构建完成后执行清理与复制。</summary>
        /// <param name="target">本次构建的目标平台。</param>
        /// <param name="pathToBuiltProject">构建产物中可执行文件的完整路径。</param>
        [PostProcessBuild(1000)]
        private static void OnPostProcessBuild(BuildTarget target, string pathToBuiltProject)
        {
            if (target != BuildTarget.StandaloneWindows64)
            {
                return;
            }

            var buildRoot = Path.GetDirectoryName(pathToBuiltProject);
            if (string.IsNullOrEmpty(buildRoot))
            {
                return;
            }

            try
            {
                DeleteUnusedPlugins(
                    Path.Combine(buildRoot, Path.GetFileNameWithoutExtension(pathToBuiltProject) + "_Data"));

                var publishDirectory = ReadPublishDirectory();
                if (!string.IsNullOrEmpty(publishDirectory) && !IsUnsafePublishDirectory(publishDirectory))
                {
                    Publish(buildRoot, publishDirectory);
                }
            }
            catch (Exception ex)
            {
                // 任何意外都不向外抛出，保证构建仍然算成功
                Debug.LogError($"[WindowsBuildPostprocess] 构建后处理失败，构建本身仍然成功：{ex}");
            }
        }

        /// <summary>删除 x64 播放器不会加载的 ARM64 插件目录。</summary>
        private static void DeleteUnusedPlugins(string dataDirectory)
        {
            var pluginDirectory = Path.Combine(dataDirectory, "Plugins", "ARM64");
            if (!Directory.Exists(pluginDirectory))
            {
                return;
            }

            try
            {
                Directory.Delete(pluginDirectory, true);
                Debug.Log($"[WindowsBuildPostprocess] 已删除未使用的插件目录：{pluginDirectory}");
            }
            catch (Exception ex)
            {
                // 删不掉也不影响构建，只提示一下
                Debug.LogError($"[WindowsBuildPostprocess] 删除插件目录失败：{pluginDirectory}\n{ex}");
            }
        }

        /// <summary>清空目标目录后，把构建产物完整复制过去；失败只弹错误。</summary>
        private static void Publish(string buildRoot, string publishDirectory)
        {
            try
            {
                ClearDirectory(publishDirectory);
                CopyDirectory(buildRoot, publishDirectory);
                Debug.Log($"[WindowsBuildPostprocess] 已复制构建产物到：{publishDirectory}");
            }
            catch (Exception ex)
            {
                var message = $"复制构建产物到 {publishDirectory} 失败，可能有程序正在运行并占用文件。\n{ex.Message}";
                Debug.LogError($"[WindowsBuildPostprocess] {message}");

                if (!Application.isBatchMode)
                {
                    EditorUtility.DisplayDialog("构建产物复制失败", message, "确定");
                }
            }
        }

        /// <summary>读取配置的发布目录；没有配置时返回 null。</summary>
        private static string? ReadPublishDirectory()
        {
            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (string.IsNullOrEmpty(projectRoot))
            {
                return null;
            }

            var settingsFile = Path.Combine(projectRoot, PublishDirectorySettingsFile);
            if (!File.Exists(settingsFile))
            {
                return null;
            }

            foreach (var line in File.ReadLines(settingsFile))
            {
                var value = line.Trim().Trim('"');
                if (value.Length > 0)
                {
                    return value;
                }
            }

            return null;
        }

        /// <summary>发布目录落在工程目录内、或包含工程目录时拒绝执行，避免误删工程。</summary>
        private static bool IsUnsafePublishDirectory(string publishDirectory)
        {
            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (string.IsNullOrEmpty(projectRoot))
            {
                return false;
            }

            var target = Path.GetFullPath(publishDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var project = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar);
            var separator = Path.DirectorySeparatorChar;
            var unsafePath = string.Equals(target, project, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(project + separator, StringComparison.OrdinalIgnoreCase)
                || project.StartsWith(target + separator, StringComparison.OrdinalIgnoreCase);

            if (unsafePath)
            {
                Debug.LogError($"[WindowsBuildPostprocess] 发布目录不能是工程目录或其上级/子目录，跳过复制：{publishDirectory}");
            }

            return unsafePath;
        }

        /// <summary>删除目标目录下的所有文件和子目录，保留目录本身。</summary>
        private static void ClearDirectory(string directory)
        {
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                File.Delete(file);
            }

            foreach (var childDirectory in Directory.EnumerateDirectories(directory))
            {
                Directory.Delete(childDirectory, true);
            }
        }

        /// <summary>递归复制源目录下的全部文件，跳过 Unity 的 IL2CPP 备份目录。</summary>
        private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
        {
            Directory.CreateDirectory(destinationDirectory);
            foreach (var file in Directory.EnumerateFiles(sourceDirectory))
            {
                File.Copy(file, Path.Combine(destinationDirectory, Path.GetFileName(file)), true);
            }

            foreach (var childDirectory in Directory.EnumerateDirectories(sourceDirectory))
            {
                var childName = Path.GetFileName(childDirectory);
                if (IsIl2CppBackupDirectory(childName))
                {
                    // 备份目录体积大且与运行无关，不复制到发布目录
                    Debug.Log($"[WindowsBuildPostprocess] 跳过 IL2CPP 备份目录：{childDirectory}");
                    continue;
                }

                CopyDirectory(childDirectory, Path.Combine(destinationDirectory, childName));
            }
        }

        /// <summary>判断目录名是否是 Unity IL2CPP 生成的备份目录。</summary>
        private static bool IsIl2CppBackupDirectory(string directoryName)
        {
            return directoryName.EndsWith(Il2CppBackupDirectorySuffix, StringComparison.OrdinalIgnoreCase);
        }
    }
}
#endif
