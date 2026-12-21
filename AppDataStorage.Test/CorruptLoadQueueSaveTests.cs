// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.AppDataStorage.Test;

using System.IO.Abstractions.TestingHelpers;

using ktsu.Semantics.Paths;

/// <summary>
/// A settings file that fails to deserialize partway through is archived and the load recovers. The
/// half-built instance System.Text.Json created before the failure must not be left hooked to process exit
/// by a setter that queued a save, or at exit it would overwrite the recovered file with the half-read
/// values, or write a stray file at the default path (ktsu-dev/AppDataStorage#407).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class CorruptLoadQueueSaveTests
{
	[ClassInitialize]
	public static void ClassSetup(TestContext testContext) => AppData.ConfigureForTesting(() => new MockFileSystem());

	[TestInitialize]
	public void SetupTest()
	{
		AppData.ClearCachedFileSystem();
		HalfReadSettings.Instances.Clear();
	}

	public sealed class HalfReadSettings : AppData<HalfReadSettings>
	{
		internal static List<HalfReadSettings> Instances { get; } = [];

		public HalfReadSettings() => Instances.Add(this);

		public string Theme
		{
			get;
			set
			{
				field = value;
				this.QueueSave();
			}
		} = "Light";

		public int Volume { get; set; } = 5;
	}

	// "Theme" is read (and its setter queues a save) before "Volume" fails, since "loud" is not an int.
	private const string HalfReadableJson = """{"Theme":"Dark","Volume":"loud"}""";

	private static AbsoluteDirectoryPath Root(string name) =>
		AbsoluteDirectoryPath.Create(OperatingSystem.IsWindows() ? "C:/" : "/") / RelativeDirectoryPath.Create(name);

	private static void WriteFile(AbsoluteFilePath path, string contents)
	{
		AppData.EnsureDirectoryExists(path);
		AppData.FileSystem.File.WriteAllText(path.ToString(), contents);
	}

	private static AbsoluteFilePath DefaultPath()
	{
		using HalfReadSettings probe = new();
		HalfReadSettings.Instances.Clear();
		return probe.FilePath;
	}

	// What ProcessExit does: dispose every instance still holding a handler, in registration order.
	private static void SimulateProcessExit()
	{
		foreach (HalfReadSettings instance in HalfReadSettings.Instances.Where(i => i.IsProcessExitHooked).ToList())
		{
			instance.Dispose();
		}
	}

	[TestMethod]
	public void AHalfReadDefaultFileDoesNotOverwriteTheRecoveredSettingsAtExit()
	{
		AbsoluteFilePath defaultPath = DefaultPath();
		WriteFile(defaultPath, HalfReadableJson);

		HalfReadSettings loaded = HalfReadSettings.LoadOrCreate();
		loaded.Theme = "Blue";
		loaded.Save();

		Assert.IsFalse(
			HalfReadSettings.Instances.Any(i => !ReferenceEquals(i, loaded) && i.IsProcessExitHooked),
			"No instance but the one returned may hold a process-exit handler after a load that archived a corrupt file.");

		SimulateProcessExit();

		HalfReadSettings.Instances.Clear();
		using HalfReadSettings reloaded = HalfReadSettings.LoadOrCreate();
		Assert.AreEqual("Blue", reloaded.Theme, "The settings the app saved must survive process exit.");
		Assert.AreEqual(5, reloaded.Volume);
	}

	[TestMethod]
	public void AHalfReadCustomFileWritesNothingToTheDefaultPathAtExit()
	{
		AbsoluteDirectoryPath root = Root("half_read_custom");
		FileName fileName = FileName.Create("custom.json");
		AbsoluteFilePath defaultPath = DefaultPath();
		WriteFile(root / fileName, HalfReadableJson);

		HalfReadSettings loaded = HalfReadSettings.LoadOrCreateIn(root, fileName);
		Assert.AreEqual("Light", loaded.Theme, "The corrupt file must be recovered to defaults.");

		Assert.IsFalse(
			HalfReadSettings.Instances.Any(i => !ReferenceEquals(i, loaded) && i.IsProcessExitHooked),
			"No instance but the one returned may hold a process-exit handler after a load that archived a corrupt file.");

		SimulateProcessExit();

		Assert.IsFalse(AppData.FileSystem.File.Exists(defaultPath.ToString()), "No file may appear at the default path.");
	}

	[TestMethod]
	public void ASaveQueuedWhileLoadingAReadableFileStillFlushesAtExit()
	{
		AbsoluteDirectoryPath root = Root("readable_queue_save");
		FileName fileName = FileName.Create("custom.json");
		WriteFile(root / fileName, """{"Theme":"Dark","Volume":9}""");

		HalfReadSettings loaded = HalfReadSettings.LoadOrCreateIn(root, fileName);
		Assert.AreEqual("Dark", loaded.Theme);
		Assert.IsTrue(loaded.IsProcessExitHooked, "The returned instance keeps the save its setter queued while loading.");
		loaded.Dispose();
	}
}
