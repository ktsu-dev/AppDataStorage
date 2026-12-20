// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.AppDataStorage.Test;

using System.IO.Abstractions;
using System.Runtime.Versioning;

using ktsu.Semantics.Paths;

/// <summary>
/// A settings file kept as a symlink, typically into a dotfiles repository, is read through the link, so
/// a save must write through it too: replacing the link with a regular file would leave the dotfiles copy
/// silently stale (ktsu-dev/AppDataStorage#381). These run against the real file system, since links are
/// what the OS does with them.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class SymlinkedSettingsFileTests
{
	private string directory = string.Empty;

	public sealed class LinkedSettings : AppData<LinkedSettings>
	{
		public string Token { get; set; } = string.Empty;
	}

	[TestInitialize]
	public void SetupTest()
	{
		directory = Path.Combine(Path.GetTempPath(), $"appdatastorage_link_{Guid.NewGuid():N}");
		Directory.CreateDirectory(Path.Combine(directory, "linked"));
		Directory.CreateDirectory(Path.Combine(directory, "dotfiles"));
		AppData.UseFileSystemOnThisThread(new FileSystem());
	}

	[TestCleanup]
	public void CleanupTest()
	{
		AppData.ClearCachedFileSystem();
		Directory.Delete(directory, recursive: true);
	}

	private AbsoluteDirectoryPath LinkedRoot => AbsoluteDirectoryPath.Create(Path.Combine(directory, "linked"));

	private string TargetPath => Path.Combine(directory, "dotfiles", "linked_settings.json");

	private string LinkPath => Path.Combine(directory, "linked", "linked_settings.json");

	private void LinkTo(string contents)
	{
		File.WriteAllText(TargetPath, contents);
		_ = File.CreateSymbolicLink(LinkPath, Path.Combine("..", "dotfiles", "linked_settings.json"));
	}

	[TestMethod]
	public void SaveWritesThroughTheLinkAndKeepsIt()
	{
		LinkTo("{\"Token\":\"from-dotfiles\"}");

		using LinkedSettings settings = LinkedSettings.LoadOrCreateIn(LinkedRoot);
		Assert.AreEqual("from-dotfiles", settings.Token, "The load must follow the link.");
		Assert.AreEqual(LinkPath, settings.FilePath.ToString(), "The test must exercise the linked path.");

		settings.Token = "changed";
		settings.Save();

		Assert.IsNotNull(new FileInfo(LinkPath).LinkTarget, "A save must leave the link in place.");
		StringAssert.Contains(File.ReadAllText(TargetPath), "changed", "A save must update the file the link points to.");
		Assert.IsFalse(File.Exists(LinkPath + ".tmp"), "No temporary file may be left beside the link.");
		Assert.IsFalse(File.Exists(LinkPath + ".bk"), "No backup may be left beside the link.");
	}

	[TestMethod]
	public void SavingTwiceKeepsTheLink()
	{
		LinkTo("{\"Token\":\"from-dotfiles\"}");

		using LinkedSettings settings = LinkedSettings.LoadOrCreateIn(LinkedRoot);
		settings.Token = "one";
		settings.Save();
		settings.Token = "two";
		settings.Save();

		Assert.IsNotNull(new FileInfo(LinkPath).LinkTarget);
		StringAssert.Contains(File.ReadAllText(TargetPath), "two");
	}

	[TestMethod]
	public void CorruptLinkedFileIsArchivedBesideItsTargetAndTheLinkKept()
	{
		LinkTo("not json");

		using LinkedSettings settings = LinkedSettings.LoadOrCreateIn(LinkedRoot);

		Assert.IsNotNull(new FileInfo(LinkPath).LinkTarget, "Recovering from a corrupt file must not move the link aside.");
		Assert.IsTrue(
			Directory.GetFiles(Path.Combine(directory, "dotfiles"), "linked_settings.json.corrupt.*").Length == 1,
			"The corrupt content must be archived beside the file the link points to.");
		Assert.IsTrue(File.Exists(TargetPath), "Defaults must be written to the file the link points to.");
	}

	[TestMethod]
	public void SaveThroughALinkWhoseTargetDirectoryIsMissingFailsAndKeepsTheLink()
	{
		_ = File.CreateSymbolicLink(LinkPath, Path.Combine("..", "missing", "linked_settings.json"));

		Assert.ThrowsExactly<DirectoryNotFoundException>(() => LinkedSettings.LoadOrCreateIn(LinkedRoot));

		Assert.IsNotNull(new FileInfo(LinkPath).LinkTarget, "A failed save must not replace a dangling link.");
	}
}
