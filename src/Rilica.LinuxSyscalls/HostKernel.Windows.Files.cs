using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    private static partial class Windows
    {
        public static FileAccess GetAccess(SafeFileHandle file)
        {
            // (one of the two is enough to write: what a shell has opened to add to may lack the other)
            const uint ReadData = 1, WriteData = 2, AppendData = 4;
            uint access = AccessOf(file);
            return ((access & ReadData) != 0 ? FileAccess.Read : 0) | ((access & (WriteData | AppendData)) != 0 ? FileAccess.Write : 0);
        }

        public static bool AreOfOneOpenFile(SafeFileHandle first, SafeFileHandle second)
        {
            try
            {
                return CompareObjectHandles(first, second);
            }
            catch (EntryPointNotFoundException)
            {
                // (Windows Server 2012, which .NET still runs on, cannot tell)
                return false;
            }
        }

        public static long Read(SafeFileHandle file, ReadOnlySpan<Buffer> buffers)
        {
            const int EndOfFile = 38, BrokenPipe = 109;
            long total = 0;
            lock (file)
            {
                foreach (var buffer in buffers)
                {
                    if (!ReadFile(file, buffer.Start, (uint)buffer.Length, out uint done, null))
                    {
                        return total > 0 || Marshal.GetLastPInvokeError() is EndOfFile or BrokenPipe ? total : LastError();
                    }

                    total += done;
                    if (done < buffer.Length)
                    {
                        break;
                    }
                }
            }

            return total;
        }

        public static long Write(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, bool append)
        {
            // (at the end that the file has when the system writes to it, whoever writes at the same time)
            var end = new Overlapped { Offset = -1 };
            long total = 0;
            if (append && buffers.Length > 1)
            {
                // One write, for nothing of another's to come between
                byte[] all = Join(buffers);
                fixed (byte* start = all)
                {
                    return Write(file, [new Buffer(start, (nuint)all.Length)], append);
                }
            }

            lock (file)
            {
                foreach (var buffer in buffers)
                {
                    if (!WriteFile(file, buffer.Start, (uint)buffer.Length, out uint done, append ? &end : null))
                    {
                        return total > 0 ? total : LastError();
                    }

                    total += done;
                    if (done < buffer.Length)
                    {
                        break;
                    }
                }
            }

            return total;
        }

        private static byte[] Join(ReadOnlySpan<Buffer> buffers)
        {
            nuint length = 0;
            foreach (var buffer in buffers)
            {
                length += buffer.Length;
            }

            byte[] all = new byte[length];
            var rest = all.AsSpan();
            foreach (var buffer in buffers)
            {
                new ReadOnlySpan<byte>(buffer.Start, (int)buffer.Length).CopyTo(rest);
                rest = rest[(int)buffer.Length..];
            }

            return all;
        }

        /// <summary>
        /// Reads or writes at a place of the call's own. Windows moves the file's there, so that is put back; the threads of
        /// this process are kept from it meanwhile, and another process that has the same open file is not.
        /// </summary>
        public static long TransferAt(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, long place, bool write)
        {
            lock (file)
            {
                long before = Seek(file, 0, FromHere);
                try
                {
                    return TransferAtOnce(file, buffers, place, write);
                }
                finally
                {
                    if (before >= 0)
                    {
                        Seek(file, before, FromStart);
                    }
                }
            }
        }

        private static long TransferAtOnce(SafeFileHandle file, ReadOnlySpan<Buffer> buffers, long place, bool write)
        {
            long total = 0;
            foreach (var buffer in buffers)
            {
                var bytes = new Span<byte>(buffer.Start, (int)buffer.Length);
                int done = bytes.Length;
                if (write)
                {
                    RandomAccess.Write(file, bytes, place + total);
                }
                else
                {
                    done = RandomAccess.Read(file, bytes, place + total);
                }

                total += done;
                if (done < bytes.Length)
                {
                    break;
                }
            }

            return total;
        }

        public static long Seek(SafeFileHandle file, long offset, int from)
        {
            lock (file)
            {
                return SetFilePointerEx(file, offset, out long place, from) ? place : LastError();
            }
        }

        [LibraryImport("kernelbase")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CompareObjectHandles(SafeFileHandle first, SafeFileHandle second);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool ReadFile(SafeFileHandle file, void* bytes, uint count, out uint done, Overlapped* at);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool WriteFile(SafeFileHandle file, void* bytes, uint count, out uint done, Overlapped* at);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetFilePointerEx(SafeFileHandle file, long offset, out long place, int from);
    }
}
