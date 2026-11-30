using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace BPUtil
{
	public partial class Logger
	{
		/// <summary>
		/// Appended to a log file's name to name the new copy that <see cref="TrimLogFile"/> writes before renaming it over the original.
		/// </summary>
		private const string TrimTempSuffix = ".trimming.tmp";
		/// <summary>
		/// When the only log file exceeds the size limit, it is trimmed to this fraction of the limit.
		/// </summary>
		private const double TrimTargetFraction = 0.9;

		private static readonly object cullingStartLock = new object();
		private static readonly object cullingPassLock = new object();
		private static readonly AutoResetEvent cullingWake = new AutoResetEvent(false);
		private static Thread cullingThread;
		private static long cullingSizeLimitBytes;
		private static volatile Func<bool> cullingAllowed;

		/// <summary>
		/// <para>Keeps the monthly log files (see <see cref="Globals.SetLoggerMonthly"/>) under a size limit, on a background thread that culls them now and again every day at midnight for as long as the process runs.</para>
		/// <para>Culling deletes the oldest log files until the total size is under the limit.  If the newest log file is the only one left and is still over the limit, its oldest lines are deleted so that it is 90% of the limit.  Only this application's monthly log files are counted or deleted; other files in the directory are left alone.</para>
		/// <para>This method can be called again to change the size limit and the permission callback; it starts the background thread only once, and later calls make it cull again promptly with the new arguments.</para>
		/// <para>The background thread may be killed at any time when the process exits.  A log file is trimmed by writing its new contents to a separate file which is then renamed over the original, so a log file is never left partly rewritten.</para>
		/// </summary>
		/// <param name="sizeLimitMB">The size limit for all of the monthly log files together, in megabytes of 1,000,000 bytes.  Values less than 1 are treated as 1.</param>
		/// <param name="allowCullingNow">(Optional) Called before each culling pass; culling is skipped that time unless it returns true.  For example, an application whose log directory may be shared by several processes could allow only the process that holds a lock on the directory to cull it.  If null, culling is always allowed.</param>
		/// <exception cref="InvalidOperationException">If <see cref="Globals.SetLoggerMonthly"/> has not been called.</exception>
		public static void StartLogCullingBackgroundThread(int sizeLimitMB, Func<bool> allowCullingNow = null)
		{
			if (Globals.MonthlyLogDirectory == null)
				throw new InvalidOperationException("Logger.StartLogCullingBackgroundThread requires that Globals.SetLoggerMonthly is called first.");
			if (sizeLimitMB < 1)
				sizeLimitMB = 1;
			lock (cullingStartLock)
			{
				Interlocked.Exchange(ref cullingSizeLimitBytes, sizeLimitMB * 1000000L);
				cullingAllowed = allowCullingNow;
				if (cullingThread == null)
				{
					cullingThread = new Thread(CullingThreadLoop);
					cullingThread.Name = "Log culling";
					cullingThread.IsBackground = true;
					cullingThread.Priority = ThreadPriority.BelowNormal;
					cullingThread.Start();
				}
				else
					cullingWake.Set();
			}
		}

		private static void CullingThreadLoop()
		{
			try
			{
				while (true)
				{
					try
					{
						Func<bool> allowed = cullingAllowed;
						if (allowed == null || allowed())
							CullLogs(Interlocked.Read(ref cullingSizeLimitBytes));
					}
					catch (ThreadAbortException) { throw; }
					catch (Exception ex)
					{
						Debug(ex, "Log culling failed.");
					}
					// Wait until midnight.  Checking the clock every minute (instead of waiting the whole time at once) keeps the
					// schedule when the computer sleeps or the clock is changed.
					DateTime nextRun = DateTime.Today.AddDays(1);
					while (true)
					{
						double ms = (nextRun - DateTime.Now).TotalMilliseconds;
						if (ms <= 0)
							break;
						if (cullingWake.WaitOne((int)Math.Ceiling(Math.Min(ms, 60000))))
							break;
					}
				}
			}
			catch (ThreadAbortException) { }
		}

		/// <summary>
		/// <para>Culls the monthly log files (see <see cref="Globals.SetLoggerMonthly"/>) once, now, on the calling thread: deletes the oldest log files until the total size is not over the limit, and if the newest log file is the only one left and is still over the limit, deletes its oldest lines so that it is 90% of the limit.</para>
		/// <para>Does nothing if <see cref="Globals.SetLoggerMonthly"/> has not been called.  See also <see cref="StartLogCullingBackgroundThread"/>.</para>
		/// </summary>
		/// <param name="sizeLimitBytes">The size limit for all of the monthly log files together, in bytes.</param>
		public static void CullLogs(long sizeLimitBytes)
		{
			if (sizeLimitBytes < 1)
				throw new ArgumentOutOfRangeException(nameof(sizeLimitBytes), "The size limit must be at least 1 byte.");
			Tuple<string, string> monthlyLog = Globals.MonthlyLog;
			if (monthlyLog == null)
				return;
			lock (cullingPassLock)
				CullLogs(monthlyLog.Item1, monthlyLog.Item2, sizeLimitBytes);
		}

		private static void CullLogs(string directory, string prefix, long sizeLimitBytes)
		{
			DirectoryInfo di = new DirectoryInfo(directory);
			if (!di.Exists)
				return;
			Regex rxLogFile = new Regex("^" + Regex.Escape(prefix) + @"_(\d{4})_(\d{2})\.txt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
			List<FileInfo> logFiles = new List<FileInfo>();
			foreach (FileInfo fi in di.GetFiles())
			{
				if (rxLogFile.IsMatch(fi.Name))
					logFiles.Add(fi);
				else if (fi.Name.EndsWith(TrimTempSuffix, StringComparison.OrdinalIgnoreCase) && rxLogFile.IsMatch(fi.Name.Substring(0, fi.Name.Length - TrimTempSuffix.Length)))
				{
					// Left behind by a trim that did not finish (the process exited).  The log file it was copied from is intact,
					// because the copy replaces it only by a rename, which is the last step.
					TryDelete(fi);
				}
			}
			// Oldest first.  The names sort by date because the year and month have fixed widths.
			logFiles.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

			long totalBytes = logFiles.Sum(f => f.Length);
			List<string> deleted = new List<string>();
			long deletedBytes = 0;
			for (int i = 0; i < logFiles.Count - 1 && totalBytes > sizeLimitBytes; i++)
			{
				long length = logFiles[i].Length; // FileInfo.Length throws after FileInfo.Delete in .NET Core.
				if (TryDelete(logFiles[i]))
				{
					totalBytes -= length;
					deletedBytes += length;
					deleted.Add(logFiles[i].Name);
				}
			}
			if (deleted.Count > 0)
				Info("Log culling deleted " + deleted.Count + " old log file" + (deleted.Count == 1 ? "" : "s") + " (" + deletedBytes + " bytes) to stay under the log size limit of " + sizeLimitBytes + " bytes: " + string.Join(", ", deleted));

			if (logFiles.Count > 0 && deleted.Count == logFiles.Count - 1)
			{
				// Only the newest log file is left.  Its size is checked again because the Info call above may have added to it.
				FileInfo newest = logFiles[logFiles.Count - 1];
				newest.Refresh();
				if (newest.Exists && newest.Length > sizeLimitBytes)
					TrimLogFile(newest.FullName, (long)(sizeLimitBytes * TrimTargetFraction), sizeLimitBytes);
			}
		}

		private static bool TryDelete(FileInfo fi)
		{
			try
			{
				fi.Delete();
				return true;
			}
			catch (ThreadAbortException) { throw; }
			catch (Exception ex)
			{
				Debug(ex, "Log culling was unable to delete \"" + fi.FullName + "\".");
				return false;
			}
		}

		/// <summary>
		/// <para>Deletes the oldest lines of a log file so that it is no larger than <paramref name="targetBytes"/> (not counting lines that are logged while this runs), and puts a line at the top which says so.</para>
		/// <para>The original is never modified.  The kept lines are copied to a new file (<see cref="TrimTempSuffix"/>), which is then renamed over the original.  If the process exits before the rename, the original is left as it was, and the next culling pass deletes the new file.  Most of the copying is done without blocking the logger; then, to include any lines that were logged meanwhile, it finishes while holding the logger's lock.</para>
		/// </summary>
		/// <param name="path">The log file.</param>
		/// <param name="targetBytes">The size to trim the log file to.</param>
		/// <param name="sizeLimitBytes">The size limit that this enforces, for the line that says the file was trimmed.</param>
		/// <returns>True if the log file was trimmed.</returns>
		private static bool TrimLogFile(string path, long targetBytes, long sizeLimitBytes)
		{
			string tempPath = path + TrimTempSuffix;
			bool renamed = false;
			try
			{
				long copiedTo;
				using (FileStream src = OpenLogForReading(path))
				using (FileStream dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1))
				{
					long length;
					// Holding the lock while reading the length ensures that no line was partly written when it was read.
					lock (lockObj)
						length = src.Length;
					if (length <= targetBytes)
						return false;

					byte[] bom = Encoding.UTF8.GetPreamble();
					byte[] head = new byte[bom.Length];
					int headLength = ReadFully(src, head, 0, head.Length);
					bool hasBom = headLength == bom.Length && head.SequenceEqual(bom);
					int bomLength = hasBom ? bom.Length : 0;

					// The line at the top says how many bytes were deleted, which is not known until the start of the kept lines is
					// found, so its length is reserved with the largest number it could contain.
					Func<long, byte[]> makeNotice = deletedBytes => Encoding.UTF8.GetBytes(DateTime.Now.ToString() + '\t' + "Log culling deleted the oldest " + deletedBytes + " bytes of this log file to stay under the log size limit of " + sizeLimitBytes + " bytes." + Environment.NewLine);
					long reservedNoticeLength = makeNotice(long.MaxValue).Length;

					long start = FindLineStart(src, Math.Max(bomLength, length - (targetBytes - bomLength - reservedNoticeLength)), length);
					if (hasBom)
						dst.Write(bom, 0, bom.Length);
					byte[] notice = makeNotice(start - bomLength);
					dst.Write(notice, 0, notice.Length);
					CopyRange(src, dst, start, length);
					copiedTo = length;
				}

				lock (lockObj)
				{
					// This process logs nothing while the lock is held.  Another process sharing the log file could append a line
					// between the final copy and the rename, which would be lost; trying again after a failed rename (the other
					// process had the file open) copies whatever it appended.
					for (int attempt = 1; ; attempt++)
					{
						using (FileStream src = OpenLogForReading(path))
						using (FileStream dst = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.None, 1))
						{
							long length = src.Length;
							if (length < copiedTo)
								throw new IOException("Log culling did not trim \"" + path + "\" because the file became smaller while it was being trimmed.");
							dst.Seek(0, SeekOrigin.End);
							CopyRange(src, dst, copiedTo, length);
							copiedTo = length;
							dst.Flush(true);
						}
						try
						{
							RenameOver(tempPath, path);
							renamed = true;
							return true;
						}
						catch (ThreadAbortException) { throw; }
						catch (Exception ex) when (attempt < 10 && (ex is IOException || ex is UnauthorizedAccessException))
						{
							Thread.Sleep(50);
						}
					}
				}
			}
			catch (ThreadAbortException) { throw; }
			catch (Exception ex)
			{
				Debug(ex, "Log culling was unable to trim \"" + path + "\".");
				return false;
			}
			finally
			{
				if (!renamed)
				{
					try { File.Delete(tempPath); }
					catch (ThreadAbortException) { throw; }
					catch { }
				}
			}
		}

		/// <summary>
		/// Opens a log file for reading without preventing the logger from appending to it.
		/// </summary>
		private static FileStream OpenLogForReading(string path)
		{
			return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
		}

		/// <summary>
		/// Returns the offset of the first line that begins at or after <paramref name="offset"/>, or <paramref name="length"/> if there is none.
		/// </summary>
		private static long FindLineStart(FileStream fs, long offset, long length)
		{
			if (offset <= 0)
				return 0;
			// The byte before the offset is checked too, in case a line begins exactly at the offset.  The search is for '\n',
			// which in UTF-8 is never part of another character.
			fs.Seek(offset - 1, SeekOrigin.Begin);
			byte[] buffer = new byte[65536];
			long position = offset - 1;
			while (position < length)
			{
				int read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, length - position));
				if (read <= 0)
					break;
				int index = Array.IndexOf(buffer, (byte)'\n', 0, read);
				if (index >= 0)
					return position + index + 1;
				position += read;
			}
			return length;
		}

		/// <summary>
		/// Copies the bytes from <paramref name="start"/> to <paramref name="end"/> of <paramref name="src"/> to the current position of <paramref name="dst"/>.
		/// </summary>
		private static void CopyRange(FileStream src, FileStream dst, long start, long end)
		{
			src.Seek(start, SeekOrigin.Begin);
			byte[] buffer = new byte[65536];
			long remaining = end - start;
			while (remaining > 0)
			{
				int read = src.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
				if (read <= 0)
					throw new EndOfStreamException("Log culling expected more data in the log file.");
				dst.Write(buffer, 0, read);
				remaining -= read;
			}
		}

		private static int ReadFully(Stream s, byte[] buffer, int offset, int count)
		{
			int total = 0;
			while (total < count)
			{
				int read = s.Read(buffer, offset + total, count - total);
				if (read <= 0)
					break;
				total += read;
			}
			return total;
		}

		/// <summary>
		/// Renames a file, replacing the destination file in one step so that a crash leaves either the original or the new file.
		/// </summary>
		private static void RenameOver(string sourcePath, string destinationPath)
		{
#if NETFRAMEWORK
			if (!Platform.IsUnix())
			{
				try
				{
					RenameOverWindows(sourcePath, destinationPath);
					return;
				}
				catch (DllNotFoundException) { }
				catch (EntryPointNotFoundException) { }
			}
			// Mono on Linux or macOS, which implements File.Replace with rename(), replacing the destination in one step.  (On
			// Windows, File.Replace uses ReplaceFile, which can fail after deleting the destination, so it is not used there.)
			File.Replace(sourcePath, destinationPath, null);
#else
			File.Move(sourcePath, destinationPath, true);
#endif
		}

#if NETFRAMEWORK
		/// <summary>
		/// Renames a file over another with MoveFileEx.  This is a separate method so that, where kernel32.dll does not exist, the
		/// exception from binding to it is thrown when this method is called, where <see cref="RenameOver"/> can catch it.
		/// </summary>
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static void RenameOverWindows(string sourcePath, string destinationPath)
		{
			if (!MoveFileEx(sourcePath, destinationPath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
			{
				int error = Marshal.GetLastWin32Error();
				string message = new System.ComponentModel.Win32Exception(error).Message;
				if (error == 5) // ERROR_ACCESS_DENIED
					throw new UnauthorizedAccessException(message);
				throw new IOException(message, unchecked((int)0x80070000 | error));
			}
		}

		private const uint MOVEFILE_REPLACE_EXISTING = 0x1;
		private const uint MOVEFILE_WRITE_THROUGH = 0x8;
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, uint dwFlags);
#endif
	}
}
