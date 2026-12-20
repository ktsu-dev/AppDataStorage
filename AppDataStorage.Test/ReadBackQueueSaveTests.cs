// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.AppDataStorage.Test;

using System.IO.Abstractions.TestingHelpers;

using ktsu.Semantics.Paths;

/// <summary>
/// Save() reads its document back into a throwaway instance. A settings type that queues a save from a
/// setter must not have that throwaway save, which used to recurse until the stack overflowed and would
/// otherwise write to the default path (ktsu-dev/AppDataStorage#402).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ReadBackQueueSaveTests
{
	[ClassInitialize]
	public static void ClassSetup(TestContext testContext) => AppData.ConfigureForTesting(() => new MockFileSystem());

	[TestInitialize]
	public void SetupTest()
	{
		AppData.ClearCachedFileSystem();
		AutoSaveSettings.Instances.Clear();
	}

	private static AbsoluteDirectoryPath Root(string name) =>
		AbsoluteDirectoryPath.Create(OperatingSystem.IsWindows() ? "C:/" : "/") / RelativeDirectoryPath.Create(name);

	public sealed class AutoSaveSettings : AppData<AutoSaveSettings>
	{
		internal static List<AutoSaveSettings> Instances { get; } = [];

		public AutoSaveSettings() => Instances.Add(this);

		public string Theme
		{
			get;
			set
			{
				field = value;
				this.QueueSave();
			}
		} = "Light";
	}

	private static string[] FilesNamed(string fileName) =>
		[.. AppData.FileSystem.Directory
			.GetFiles(AppData.FileSystem.Path.GetPathRoot(AppData.FileSystem.Directory.GetCurrentDirectory())!, "*", SearchOption.AllDirectories)
			.Where(f => string.Equals(AppData.FileSystem.Path.GetFileName(f), fileName, StringComparison.Ordinal))];

	[TestMethod]
	public void ASetterThatQueuesASaveLoadsSavesAndReloadsIntoItsOwnFile()
	{
		AbsoluteDirectoryPath root = Root("setter_queue_save");
		FileName fileName = FileName.Create("custom.json");
		AutoSaveSettings settings = AutoSaveSettings.LoadOrCreateIn(root, fileName);
		string filePath = settings.FilePath.ToString();

		settings.Theme = "Dark";
		settings.Save();
		settings.Dispose();

		using (AutoSaveSettings reloaded = AutoSaveSettings.LoadOrCreateIn(root, fileName))
		{
			Assert.AreEqual("Dark", reloaded.Theme);
			reloaded.Save();
		}

		Assert.AreEqual(1, AppData.FileSystem.Directory.GetFiles(root.ToString(), "custom.json").Length, "The targeted file must exist.");
		Assert.IsEmpty(FilesNamed("auto_save_settings.json"), "No read-back copy may write to the default path.");
		Assert.IsFalse(AutoSaveSettings.Instances.Any(i => i.IsProcessExitHooked), "No instance may be left holding a process-exit handler.");
		Assert.IsTrue(AppData.FileSystem.File.Exists(filePath));
	}

	[TestMethod]
	public void ASetterThatQueuesASaveSurvivesLoadOrCreateOfDefaults()
	{
		using AutoSaveSettings settings = AutoSaveSettings.LoadOrCreate();
		settings.Theme = "Dark";
		settings.Save();

		Assert.IsFalse(
			AutoSaveSettings.Instances.Where(i => !ReferenceEquals(i, settings)).Any(i => i.IsProcessExitHooked),
			"A read-back copy must not keep a process-exit handler.");
	}
}
