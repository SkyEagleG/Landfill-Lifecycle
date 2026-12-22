#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using Game.Serialization;
using Unity.Collections;
using Unity.Jobs;

namespace LANDFILLLIFECYCLE
{
    // Used only around the explicit disposable Corner 4 save. Keep the game's
    // ordering, compression, serialization jobs and output format.
    internal sealed class LandfillDisposableSaveBuffers : IDisposable
    {
        private const int ChunkSize = 1024 * 1024;
        private static LandfillDisposableSaveBuffers s_Active;
        private readonly string m_Folder;
        private readonly byte[] m_Transfer = new byte[ChunkSize];
        private readonly Dictionary<WriteBuffer, (string Path, int Length)> m_Spilled =
            new Dictionary<WriteBuffer, (string, int)>();
        private readonly List<(MethodBase Original, MethodInfo Hook)> m_Hooks =
            new List<(MethodBase, MethodInfo)>();
        private readonly object m_Harmony;
        private readonly MethodInfo m_Patch, m_Unpatch;
        private readonly Type m_HarmonyMethod;
        private int m_NextFile, m_Restored;
        private long m_BytesSpilled, m_BytesOnDisk;

        internal LandfillDisposableSaveBuffers(string folder)
        {
            if (s_Active != null || Directory.Exists(folder))
                throw new InvalidOperationException("A disposable save buffer spool already exists.");
            Type harmony = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("HarmonyLib.Harmony", false))
                .FirstOrDefault(type => type != null);
            if (harmony == null) throw new InvalidOperationException("The isolated save trial needs the loaded patch library.");
            m_HarmonyMethod = harmony.Assembly.GetType("HarmonyLib.HarmonyMethod", true);
            m_Harmony = Activator.CreateInstance(harmony, "LandfillLifecycle.DisposableSaveBuffers");
            m_Patch = harmony.GetMethods().Single(method => method.Name == "Patch" &&
                method.GetParameters().Length >= 3 && method.GetParameters()[1].Name == "prefix" &&
                method.GetParameters()[2].Name == "postfix");
            m_Unpatch = harmony.GetMethod("Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) });
            m_Folder = Directory.CreateDirectory(folder).FullName;
            try
            {
                Hook(typeof(WriteBuffer).GetMethod(nameof(WriteBuffer.Done), new[] { typeof(JobHandle) }), nameof(SpillWhenDone), 2);
                var write = typeof(WriteSystem).GetMethod("WriteBuffer", BindingFlags.NonPublic | BindingFlags.Instance);
                Hook(write, nameof(RestoreBeforeWrite), 1);
                Hook(write, nameof(CompleteAfterWrite), 2);
                s_Active = this;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Hook(MethodBase original, string name, int slot)
        {
            if (original == null || m_Unpatch == null)
                throw new InvalidOperationException("The native save buffer hooks do not match this build.");
            MethodInfo hook = typeof(LandfillDisposableSaveBuffers).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            var args = new object[m_Patch.GetParameters().Length];
            args[0] = original;
            args[slot] = Activator.CreateInstance(m_HarmonyMethod, hook);
            m_Patch.Invoke(m_Harmony, args);
            m_Hooks.Add((original, hook));
        }

        private static void SpillWhenDone(WriteBuffer __instance)
        {
            var scope = s_Active;
            if (scope == null) return;
            __instance.CompleteDependencies();
            var bytes = __instance.buffer;
            int length = bytes.Length;
            if (length < ChunkSize) return;
            string path = Path.Combine(scope.m_Folder, $"{scope.m_NextFile++}.deflate");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var stream = new DeflateStream(file, CompressionLevel.Fastest))
            {
                var source = bytes.AsArray();
                for (int offset = 0; offset < length; offset += ChunkSize)
                {
                    int count = Math.Min(ChunkSize, length - offset);
                    NativeArray<byte>.Copy(source, offset, scope.m_Transfer, 0, count);
                    stream.Write(scope.m_Transfer, 0, count);
                }
            }
            scope.m_Spilled.Add(__instance, (path, length));
            scope.m_BytesSpilled += length;
            scope.m_BytesOnDisk += new FileInfo(path).Length;
            bytes.Clear();
            bytes.Capacity = 1;
        }

        private static void RestoreBeforeWrite(WriteBuffer buffer, out bool __state)
        {
            __state = false;
            var scope = s_Active;
            if (scope == null || !scope.m_Spilled.TryGetValue(buffer, out var spilled)) return;
            var bytes = buffer.buffer;
            if (bytes.Length != 0) throw new InvalidOperationException("A spooled save buffer was modified before writing.");
            using (var file = new FileStream(spilled.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var stream = new DeflateStream(file, CompressionMode.Decompress))
            {
                bytes.Capacity = spilled.Length;
                bytes.ResizeUninitialized(spilled.Length);
                var target = bytes.AsArray();
                for (int offset = 0; offset < spilled.Length; offset += ChunkSize)
                {
                    int count = Math.Min(ChunkSize, spilled.Length - offset);
                    int read = 0;
                    while (read < count)
                    {
                        int received = stream.Read(scope.m_Transfer, read, count - read);
                        if (received == 0) throw new EndOfStreamException();
                        read += received;
                    }
                    NativeArray<byte>.Copy(scope.m_Transfer, 0, target, offset, count);
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("The spooled save buffer is larger than expected.");
            }
            File.Delete(spilled.Path);
            scope.m_Spilled.Remove(buffer);
            scope.m_Restored++;
            __state = true;
        }

        private static void CompleteAfterWrite(WriteSystem __instance, bool __state)
        {
            if (__state) __instance.writeDependency.Complete();
        }

        internal string Summary => $"spilledBytes={m_BytesSpilled} temporaryCompressedBytes={m_BytesOnDisk} restoredBuffers={m_Restored} pendingBuffers={m_Spilled.Count}";
        internal bool Complete => m_Spilled.Count == 0 && m_NextFile == m_Restored;

        public void Dispose()
        {
            if (s_Active == this) s_Active = null;
            foreach (var hook in m_Hooks)
                m_Unpatch.Invoke(m_Harmony, new object[] { hook.Original, hook.Hook });
            // Keep a nonempty spool as evidence if serialization failed.
            if (Directory.Exists(m_Folder) && !Directory.EnumerateFileSystemEntries(m_Folder).Any())
                Directory.Delete(m_Folder);
        }
    }
}
#endif
