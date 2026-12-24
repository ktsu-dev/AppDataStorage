// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.AppDataStorage.Test;

using System.IO.Abstractions.TestingHelpers;

using ktsu.Semantics.Paths;

/// <summary>
/// Every instance with a queued save hooks <see cref="AppDomain.ProcessExit"/>. One instance whose save
/// fails there must not crash the process or stop the instances registered after it from saving
/// (ktsu-dev/AppDataStorage#352).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ProcessExitFlushTests
{
	[ClassInitialize]
	public static void ClassSetup(TestContext testContext) => AppData.ConfigureForTesting(() => new MockFileSystem());

	[TestInitialize]
	public void SetupTest() => AppData.ClearCachedFileSystem();

	private static AbsoluteDirectoryPath Root(string name) =>
		AbsoluteDirectoryPath.Create(OperatingSystem.IsWindows() ? "C:/" : "/") / RelativeDirectoryPath.Create(name);

	public sealed class FirstSettings : AppData<FirstSettings>
	{
		public int Value { get; set; }
	}

	public sealed class SecondSettings : AppData<SecondSettings>
	{
		public int Value { get; set; }
	}

	private static void MakeUnwritable(AbsoluteDirectoryPath directory)
	{
		// A file where the settings directory should be, so creating the directory throws IOException.
		string path = directory.ToString();
		if (AppData.FileSystem.Directory.Exists(path))
		{
			AppData.FileSystem.Directory.Delete(path, recursive: true);
		}

		AppData.FileSystem.File.WriteAllText(path, "x");
	}

	[TestMethod]
	public void AFailedExitFlushNeitherThrowsNorStopsTheNextInstanceSaving()
	{
		AbsoluteDirectoryPath rootA = Root("exit_flush_a");
		AbsoluteDirectoryPath rootB = Root("exit_flush_b");
		FirstSettings first = FirstSettings.LoadOrCreateIn(rootA);
		SecondSettings second = SecondSettings.LoadOrCreateIn(rootB);

		first.Value = 1;
		first.QueueSave();
		second.Value = 42;
		second.QueueSave();
		Assert.IsTrue(first.IsProcessExitHooked);
		Assert.IsTrue(second.IsProcessExitHooked);

		MakeUnwritable(rootA);

		// The order ProcessExit would call them in: the first one registered fails.
		first.OnProcessExit();
		second.OnProcessExit();

		using SecondSettings reloaded = SecondSettings.LoadOrCreateIn(rootB);
		Assert.AreEqual(42, reloaded.Value, "The second instance's queued save must still be written.");
		Assert.IsFalse(first.IsProcessExitHooked, "A failed save must still release the process-exit handler.");
		Assert.IsFalse(second.IsProcessExitHooked);
	}

	[TestMethod]
	public void AnExplicitDisposeStillThrowsWhenItsSaveFailsAndReleasesTheHandler()
	{
		AbsoluteDirectoryPath root = Root("explicit_dispose_fail");
		FirstSettings settings = FirstSettings.LoadOrCreateIn(root);
		settings.Value = 7;
		settings.QueueSave();
		Assert.IsTrue(settings.IsProcessExitHooked);

		MakeUnwritable(root);

		Assert.ThrowsExactly<IOException>(settings.Dispose);
		Assert.IsFalse(settings.IsProcessExitHooked, "A failed save must still release the process-exit handler.");
	}
}
