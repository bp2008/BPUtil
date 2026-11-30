using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BPUtil;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace UnitTests
{
	[TestClass]
	public class TestLoggerCulling
	{
		private string dir;
		private string prefix;

		[TestInitialize]
		public void Init()
		{
			dir = Path.Combine(Path.GetTempPath(), "BPUtilLogCullingTest_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
			Globals.SetLoggerMonthly(dir);
			string name = Path.GetFileName(Globals.ErrorFilePath);
			prefix = name.Substring(0, name.Length - "_yyyy_MM.txt".Length);
			Logger.logType = LoggingMode.File;
		}

		[TestCleanup]
		public void Cleanup()
		{
			Globals.OverrideErrorFilePath(null);
			try { Directory.Delete(dir, true); }
			catch { }
		}

		private string LogPath(DateTime month)
		{
			return Path.Combine(dir, prefix + "_" + month.Year.ToString("0000") + "_" + month.Month.ToString("00") + ".txt");
		}

		/// <summary>Writes a log file of the given size (or a little less) made of numbered lines, with a UTF-8 BOM.</summary>
		private static void WriteLog(string path, long bytes, string filler = "filler")
		{
			StringBuilder sb = new StringBuilder();
			int i = 0;
			while (true)
			{
				string line = i.ToString("D8") + " " + filler + " " + new string('x', 80) + "\r\n";
				if (3 + sb.Length + line.Length > bytes)
					break;
				sb.Append(line);
				i++;
			}
			File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
		}

		[TestMethod]
		public void SetLoggerMonthly_WritesToThisMonthsFile_AndCreatesTheDirectory()
		{
			Directory.Delete(dir, true);
			Logger.Info("hello monthly");
			string path = LogPath(DateTime.Now);
			Assert.AreEqual(Path.GetFullPath(path), Path.GetFullPath(Globals.ErrorFilePath));
			Assert.IsTrue(File.Exists(path));
			StringAssert.Contains(File.ReadAllText(path), "hello monthly");
			Assert.AreEqual(Path.GetFullPath(dir).Replace('\\', '/').TrimEnd('/') + '/', Globals.MonthlyLogDirectory);
		}

		[TestMethod]
		public void OverrideErrorFilePath_ClearsMonthlyLogDirectory()
		{
			Assert.IsNotNull(Globals.MonthlyLogDirectory);
			Globals.OverrideErrorFilePath(() => Path.Combine(dir, "x.txt"));
			Assert.IsNull(Globals.MonthlyLogDirectory);
		}

		[TestMethod]
		public void CullLogs_DeletesOldestFiles_UntilUnderTheLimit()
		{
			DateTime now = DateTime.Now;
			for (int i = 0; i < 4; i++)
				WriteLog(LogPath(now.AddMonths(-i)), 1000);
			// A month 13 months ago sorts before the others even though its month number is larger.
			WriteLog(LogPath(now.AddMonths(-13)), 1000);
			string other = Path.Combine(dir, "other.txt");
			string otherWithPrefix = Path.Combine(dir, prefix + "_notes.txt");
			WriteLog(other, 50000);
			WriteLog(otherWithPrefix, 50000);

			Logger.CullLogs(2500);

			Assert.IsFalse(File.Exists(LogPath(now.AddMonths(-13))));
			Assert.IsFalse(File.Exists(LogPath(now.AddMonths(-3))));
			Assert.IsFalse(File.Exists(LogPath(now.AddMonths(-2))));
			Assert.IsTrue(File.Exists(LogPath(now.AddMonths(-1))));
			Assert.IsTrue(File.Exists(LogPath(now)));
			Assert.IsTrue(File.Exists(other));
			Assert.IsTrue(File.Exists(otherWithPrefix));
			StringAssert.Contains(File.ReadAllText(LogPath(now)), "Log culling deleted 3 old log files");
		}

		[TestMethod]
		public void CullLogs_UnderTheLimit_DoesNothing()
		{
			DateTime now = DateTime.Now;
			WriteLog(LogPath(now.AddMonths(-1)), 1000);
			WriteLog(LogPath(now), 1000);
			byte[] before = File.ReadAllBytes(LogPath(now));
			Logger.CullLogs(2000);
			Assert.IsTrue(File.Exists(LogPath(now.AddMonths(-1))));
			CollectionAssert.AreEqual(before, File.ReadAllBytes(LogPath(now)));
		}

		[TestMethod]
		public void CullLogs_TrimsTheOnlyFile_ToNinetyPercentOfTheLimit()
		{
			string path = LogPath(DateTime.Now);
			WriteLog(path, 30000);
			byte[] original = File.ReadAllBytes(path);

			Logger.CullLogs(10000);

			byte[] trimmed = File.ReadAllBytes(path);
			Assert.IsTrue(trimmed.Length <= 9000, "Trimmed to " + trimmed.Length + " bytes");
			Assert.IsTrue(trimmed.Length > 9000 - 100, "Trimmed to " + trimmed.Length + " bytes; it should be within one line of the target");
			CollectionAssert.AreEqual(new byte[] { 0xEF, 0xBB, 0xBF }, trimmed.Take(3).ToArray());

			string text = new UTF8Encoding(false).GetString(trimmed, 3, trimmed.Length - 3);
			int noticeEnd = text.IndexOf("\r\n") + 2;
			string notice = text.Substring(0, noticeEnd);
			string kept = text.Substring(noticeEnd);
			Match m = Regex.Match(notice, @"Log culling deleted the oldest (\d+) bytes of this log file to stay under the log size limit of 10000 bytes\.");
			Assert.IsTrue(m.Success, notice);
			long deletedBytes = long.Parse(m.Groups[1].Value);

			// The kept part is exactly the end of the original, starting at a line boundary.
			byte[] keptBytes = Encoding.UTF8.GetBytes(kept);
			Assert.AreEqual(original.Length - 3 - deletedBytes, keptBytes.Length);
			CollectionAssert.AreEqual(original.Skip(original.Length - keptBytes.Length).ToArray(), keptBytes);
			Assert.IsTrue(Regex.IsMatch(kept, @"^\d{8} filler x+\r\n"), kept.Substring(0, 20));
			Assert.AreEqual(0, Directory.GetFiles(dir, "*.tmp").Length);
		}

		[TestMethod]
		public void CullLogs_TrimsTheOnlyFile_WhenItIsNotThisMonths()
		{
			string path = LogPath(DateTime.Now.AddMonths(-1));
			WriteLog(path, 30000);
			Logger.CullLogs(10000);
			Assert.IsTrue(new FileInfo(path).Length <= 9000);
		}

		[TestMethod]
		public void CullLogs_DeletesOldFiles_ThenTrimsTheNewest()
		{
			DateTime now = DateTime.Now;
			WriteLog(LogPath(now.AddMonths(-1)), 5000);
			WriteLog(LogPath(now), 30000);
			Logger.CullLogs(10000);
			Assert.IsFalse(File.Exists(LogPath(now.AddMonths(-1))));
			Assert.IsTrue(new FileInfo(LogPath(now)).Length <= 9000);
		}

		[TestMethod]
		public void CullLogs_TrimKeepsEveryLineLoggedWhileTrimming()
		{
			string path = LogPath(DateTime.Now);
			WriteLog(path, 30 * 1000 * 1000);
			int written = 0;
			bool stop = false;
			Thread writer = new Thread(() =>
			{
				while (!Volatile.Read(ref stop))
				{
					Logger.Info("concurrent " + written);
					Interlocked.Increment(ref written);
				}
			});
			writer.Start();
			while (Volatile.Read(ref written) < 50)
				Thread.Sleep(1);
			int before = Volatile.Read(ref written);
			Stopwatch sw = Stopwatch.StartNew();
			Logger.CullLogs(10 * 1000 * 1000);
			sw.Stop();
			int during = Volatile.Read(ref written) - before;
			while (Volatile.Read(ref written) < before + during + 50)
				Thread.Sleep(1);
			Volatile.Write(ref stop, true);
			writer.Join();

			Console.WriteLine("Trimmed in " + sw.ElapsedMilliseconds + " ms while " + during + " lines were logged.");
			Assert.IsTrue(during > 0, "No lines were logged while trimming, so this test proved nothing.");
			string[] lines = File.ReadAllLines(path);
			StringAssert.Contains(lines[0], "Log culling deleted the oldest");
			List<int> numbers = lines.Select(l => Regex.Match(l, @"\tconcurrent (\d+)$")).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).ToList();
			Assert.AreEqual(written, numbers.Count, "Every line that was logged is still in the file");
			for (int i = 0; i < numbers.Count; i++)
				Assert.AreEqual(i, numbers[i]);
			Assert.IsTrue(new FileInfo(path).Length < 10 * 1000 * 1000);
		}

		[TestMethod]
		public void CullLogs_DeletesFilesLeftByAnUnfinishedTrim()
		{
			string path = LogPath(DateTime.Now);
			WriteLog(path, 1000);
			string leftover = path + ".trimming.tmp";
			string notOurs = Path.Combine(dir, "other.txt.trimming.tmp");
			WriteLog(leftover, 500);
			WriteLog(notOurs, 500);
			Logger.CullLogs(1000000);
			Assert.IsFalse(File.Exists(leftover));
			Assert.IsTrue(File.Exists(notOurs));
			Assert.IsTrue(File.Exists(path));
		}

		[TestMethod]
		public void StartLogCullingBackgroundThread_HonorsPermission_AndCullsAgainWhenCalledAgain()
		{
			DateTime now = DateTime.Now;
			string old = LogPath(now.AddMonths(-1));
			WriteLog(old, 1200000);
			WriteLog(LogPath(now), 1000);

			System.Reflection.FieldInfo threadField = typeof(Logger).GetField("cullingThread", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			Logger.StartLogCullingBackgroundThread(1, () => false);
			Thread thread = (Thread)threadField.GetValue(null);
			Assert.IsNotNull(thread);
			Thread.Sleep(1000);
			Assert.IsTrue(File.Exists(old), "Culling was not allowed");

			Logger.StartLogCullingBackgroundThread(1, () => true);
			Stopwatch sw = Stopwatch.StartNew();
			while (File.Exists(old) && sw.ElapsedMilliseconds < 10000)
				Thread.Sleep(50);
			Assert.IsFalse(File.Exists(old), "The second call made the running thread cull with the new permission");
			Assert.AreSame(thread, threadField.GetValue(null), "The second call did not start another thread");
			Assert.IsTrue(thread.IsAlive);
		}

		[TestMethod]
		public void StartLogCullingBackgroundThread_RequiresSetLoggerMonthly()
		{
			Globals.OverrideErrorFilePath(null);
			Assert.ThrowsException<InvalidOperationException>(() => Logger.StartLogCullingBackgroundThread(100));
		}
	}
}
