// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.AppDataStorage;

using System.Diagnostics;
using System.IO.Abstractions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using ktsu.CaseConverter;
using ktsu.RoundTripStringJsonConverter;
using ktsu.Semantics.Paths;

/// <summary>
/// Provides static helper methods and properties for managing application data storage.
/// </summary>
public static class AppData
{
	/// <summary>
	/// Gets the path where persistent data is stored for this application.
	/// </summary>
	public static AbsoluteDirectoryPath Path => AppDataPath / AppDomain;

	/// <summary>
	/// Gets the application domain as a relative directory path.
	/// </summary>
	internal static RelativeDirectoryPath AppDomain => RelativeDirectoryPath.Create(System.AppDomain.CurrentDomain.FriendlyName);

	/// <summary>
	/// Gets the application data path as an absolute directory path.
	/// </summary>
	internal static AbsoluteDirectoryPath AppDataPath => AbsoluteDirectoryPath.Create(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create));

	/// <summary>
	/// Gets the JSON serializer options used for serializing and deserializing app data.
	/// </summary>
	internal static JsonSerializerOptions JsonSerializerOptions { get; } = new(JsonSerializerDefaults.General)
	{
		WriteIndented = true,
		IncludeFields = true,
		ReferenceHandler = ReferenceHandler.Preserve,
		// NaN and the infinities are ordinary settings values ("no limit", "not measured yet").
		// Without this they make Save() throw. Finite numbers are still written as JSON numbers.
		NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
		TypeInfoResolver = new DefaultJsonTypeInfoResolver
		{
			Modifiers = { UseNonPublicSettersOfAppDataProperties },
		},
		Converters =
		{
			new JsonStringEnumConverter(),
			new RoundTripStringJsonConverterFactory(),
		}
	};

	/// <summary>
	/// Lets deserialization use the non-public setter of a public property on any object in an
	/// <see cref="AppData{T}"/> graph: the <see cref="AppData{T}"/> type itself and the settings objects it holds.
	/// </summary>
	/// <remarks>
	/// System.Text.Json writes a public property whose setter is private, protected or internal, but skips
	/// it when reading unless it has <see cref="JsonIncludeAttribute"/>. Nothing fails, so the stored value
	/// silently loads back as its default and the next save erases it. <c>{ get; private set; }</c> is the
	/// natural shape for an encapsulated setting, at the top level or in a nested group such as
	/// <c>Window</c> or <c>Audio</c>, so the setter is used instead. These options only ever serialize an
	/// <see cref="AppData{T}"/> graph, so this reaches no other caller's serialization. Only properties
	/// already in the contract are touched, so <see cref="JsonIgnoreAttribute"/> still applies, and types
	/// written by a converter have no object contract, so they are unaffected.
	/// </remarks>
	/// <param name="typeInfo">The contract being built.</param>
	internal static void UseNonPublicSettersOfAppDataProperties(JsonTypeInfo typeInfo)
	{
		if (typeInfo.Kind != JsonTypeInfoKind.Object)
		{
			return;
		}

		foreach (JsonPropertyInfo property in typeInfo.Properties)
		{
			if (property.Set is null
				&& property.AttributeProvider is PropertyInfo clrProperty
				&& clrProperty.GetSetMethod(nonPublic: true) is MethodInfo setter
				&& !setter.IsPublic)
			{
				property.Set = (target, value) => InvokeSetter(setter, target, value);
			}
		}
	}

	/// <summary>
	/// Throws before a save writes a document that the load path could not read back.
	/// </summary>
	/// <remarks>
	/// <see cref="ReferenceHandler.Preserve"/> writes a dictionary key that starts with <c>$</c>, such as
	/// <c>"$HOME"</c>, but rejects it when reading. Because the load path archives a file it cannot read and
	/// falls back to defaults, such a save would succeed and the next launch would silently reset every
	/// setting (ktsu-dev/AppDataStorage#376). Reading the document back here turns that data loss into an
	/// error at save time, while the file on disk is still the last good copy.
	/// </remarks>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="jsonString">The document about to be written.</param>
	/// <exception cref="JsonException">Thrown when the document cannot be deserialized as <typeparamref name="T"/>.</exception>
	internal static void EnsureReadsBack<T>(string jsonString) where T : AppData<T>, new()
	{
		try
		{
			// Discard, not Dispose: a setter, constructor or IJsonOnDeserialized callback that calls QueueSave()
			// queues a save on this throwaway copy, and Dispose() would run it, reading back again without end
			// (ktsu-dev/AppDataStorage#402). The copy has no Root or file name either, so its save would land
			// at the default path rather than the file being saved.
			JsonSerializer.Deserialize<T>(jsonString, JsonSerializerOptions)?.DiscardWithoutSaving();
		}
		catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or NotSupportedException)
		{
			throw new JsonException(
				$"{typeof(T).Name} was not saved, because the saved file could not be loaded again: {ex.Message} " +
				"A dictionary key that starts with '$' is the usual cause.",
				ex);
		}
	}

	/// <summary>
	/// Removes a top-level <c>"$schema"</c> property, which a user adds by hand for editor validation.
	/// </summary>
	/// <remarks>
	/// Under <see cref="ReferenceHandler.Preserve"/> System.Text.Json rejects any unknown property that
	/// starts with <c>$</c>, though it ignores other unknown properties. Without this, adding
	/// <c>"$schema"</c> would get the whole file archived as corrupt and every setting reset to its
	/// default (ktsu-dev/AppDataStorage#376). A document that cannot be parsed is returned unchanged, so it
	/// fails in the deserializer as before.
	/// </remarks>
	/// <param name="jsonString">The document read from disk.</param>
	/// <returns>The document without its top-level <c>"$schema"</c> property.</returns>
	internal static string WithoutSchemaProperty(string jsonString)
	{
		if (!jsonString.Contains("\"$schema\""))
		{
			return jsonString;
		}

		try
		{
			if (JsonNode.Parse(jsonString) is JsonObject root && root.Remove("$schema"))
			{
				return root.ToJsonString();
			}
		}
		catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
		{
			// Not a readable object: leave it to the deserializer, which archives it as corrupt.
		}

		return jsonString;
	}

	/// <summary>
	/// The type that first used each settings file, per file system, so two types never share one file.
	/// </summary>
	/// <remarks>
	/// Keyed by file system as well as path, because each test thread gets its own mock file system and
	/// the same path there is a different file.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0028:Simplify collection initialization", Justification = "ConditionalWeakTable has no collection initializer on netstandard2.0, so [] does not compile there.")]
	private static readonly ConditionalWeakTable<IFileSystem, Dictionary<string, Type>> FileOwners = new();

	/// <summary>
	/// Records that <typeparamref name="T"/> uses <paramref name="filePath"/>, and throws if a different type
	/// already does.
	/// </summary>
	/// <remarks>
	/// The default file name is the simple type name in snake case, so <c>PluginA.Settings</c> and
	/// <c>PluginB.Settings</c>, or <c>Gen&lt;int&gt;</c> and <c>Gen&lt;string&gt;</c>, resolve to the same file.
	/// Each type holds its own lock, and each would load the other's file without error and save over it,
	/// silently wiping the other's data (ktsu-dev/AppDataStorage#336). The default name is not changed,
	/// because that would move existing users' data. A collision is an error instead, raised the first
	/// time the second type loads or saves.
	/// </remarks>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="filePath">The settings file the type is about to read or write.</param>
	/// <exception cref="InvalidOperationException">Thrown when a different type already uses <paramref name="filePath"/>.</exception>
	internal static void ClaimFile<T>(AbsoluteFilePath filePath) where T : AppData<T>, new()
	{
		Dictionary<string, Type> owners = FileOwners.GetValue(FileSystem, _ => new(PathComparer));
		string key = filePath.ToString();
		lock (owners)
		{
			if (!owners.TryGetValue(key, out Type? owner))
			{
				owners[key] = typeof(T);
				return;
			}

			if (owner != typeof(T))
			{
				throw new InvalidOperationException(
					$"{Describe(typeof(T))} cannot use '{key}', because {Describe(owner)} already uses it. " +
					"Two app data types with the same name share a default file name. Give one of them its own file " +
					"with the LoadOrCreate(fileName) or LoadOrCreate(subdirectory) overloads.");
			}
		}
	}

	/// <summary>
	/// File names are case-insensitive on Windows and, by default, on macOS.
	/// </summary>
	private static StringComparer PathComparer =>
		RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
			? StringComparer.OrdinalIgnoreCase
			: StringComparer.Ordinal;

	/// <summary>
	/// Names a type with its namespace and generic arguments, which is what tells two colliding types apart.
	/// </summary>
	/// <param name="type">The type to name.</param>
	/// <returns>The readable full name.</returns>
	private static string Describe(Type type) =>
		type.IsGenericType
			? $"{type.Namespace}.{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(Describe))}>"
			: type.FullName ?? type.Name;

	/// <summary>
	/// Calls a setter through reflection, throwing what the setter throws rather than the
	/// <see cref="TargetInvocationException"/> reflection wraps it in.
	/// </summary>
	/// <remarks>
	/// The load path recovers from a value the setter rejects (an <see cref="ArgumentException"/>, say) by
	/// archiving the file and falling back. A wrapped exception does not match that recovery, so a stored
	/// value a private setter rejects would otherwise escape LoadOrCreate() and every Get().
	/// </remarks>
	/// <param name="setter">The setter to call.</param>
	/// <param name="target">The object whose property is set.</param>
	/// <param name="value">The value to set.</param>
	private static void InvokeSetter(MethodInfo setter, object target, object? value)
	{
		try
		{
			setter.Invoke(target, [value]);
		}
		catch (TargetInvocationException ex) when (ex.InnerException is not null)
		{
			ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
		}
	}

	/// <summary>
	/// Thread-local factory for creating file system instances to ensure test isolation.
	/// </summary>
	private static Func<IFileSystem>? FileSystemFactory;

	/// <summary>
	/// Thread-local storage for file system instances to ensure each test gets its own persistent instance.
	/// </summary>
	private static readonly ThreadLocal<IFileSystem?> ThreadLocalFileSystem = new();

	/// <summary>
	/// Gets the file system abstraction used for file operations.
	/// Uses thread-local instance if set, otherwise returns the default filesystem.
	/// </summary>
	internal static IFileSystem FileSystem
	{
		get
		{
			// If we have a thread-local instance, return it
			if (ThreadLocalFileSystem.Value is not null)
			{
				return ThreadLocalFileSystem.Value;
			}

			// If we have a factory but no instance yet, create one and cache it
			if (FileSystemFactory is not null)
			{
				ThreadLocalFileSystem.Value = FileSystemFactory();
				return ThreadLocalFileSystem.Value;
			}

			// Fall back to default filesystem
			return DefaultFileSystem;
		}
	}

	/// <summary>
	/// The default file system implementation used when no thread-local override is set.
	/// </summary>
	private static IFileSystem DefaultFileSystem { get; } = new FileSystem();

	/// <summary>
	/// Ensures that the directory for the specified file path exists.
	/// </summary>
	/// <param name="path">The file path for which to ensure the directory exists.</param>
	internal static void EnsureDirectoryExists(AbsoluteFilePath path)
	{
		if (path?.IsEmpty() ?? true)
		{
			return;
		}

		AbsoluteDirectoryPath dirPath = path.AbsoluteDirectoryPath;
		if (!string.IsNullOrEmpty(dirPath))
		{
			EnsureDirectoryExists(dirPath);
		}
	}

	/// <summary>
	/// Ensures that the specified directory path exists.
	/// </summary>
	/// <param name="path">The directory path to ensure exists.</param>
	internal static void EnsureDirectoryExists(AbsoluteDirectoryPath path)
	{
		if (path?.IsEmpty() ?? true)
		{
			return;
		}

		FileSystem.Directory.CreateDirectory(path);
	}

	/// <summary>
	/// Returns the file that <paramref name="filePath"/> finally names when it is a symbolic link, or
	/// <paramref name="filePath"/> itself when it is not a link or does not exist.
	/// </summary>
	/// <remarks>
	/// Keeping a settings file as a link into a dotfiles repository is a common Linux and macOS setup. A
	/// save renames a newly written file over the settings file, and recovery moves an unreadable one aside,
	/// so both must act on the file the link names: acting on the link would replace it with a regular
	/// file, and the dotfiles copy would go stale without any error (ktsu-dev/AppDataStorage#381). A link
	/// whose target is missing resolves to that target, so a save creates it, or fails if its directory is
	/// missing, rather than replacing the link. The file system abstraction resolves links from .NET 6 on,
	/// so the netstandard builds keep acting on the path as given.
	/// </remarks>
	/// <param name="filePath">The settings file path, which may be a link.</param>
	/// <returns>The path of the file to read, write and archive.</returns>
	internal static AbsoluteFilePath ResolveLinks(AbsoluteFilePath filePath)
	{
#if NET6_0_OR_GREATER
		if (FileSystem.FileInfo.New(filePath).LinkTarget is not null
			&& FileSystem.File.ResolveLinkTarget(filePath, returnFinalTarget: true) is IFileSystemInfo target)
		{
			return AbsoluteFilePath.Create(target.FullName);
		}
#endif

		return filePath;
	}

	/// <summary>
	/// Creates a temporary file path by appending a ".tmp" suffix to the specified file path.
	/// </summary>
	/// <param name="filePath">The original file path.</param>
	/// <returns>The temporary file path.</returns>
	internal static AbsoluteFilePath MakeTempFilePath(AbsoluteFilePath filePath) => filePath.WithSuffix(".tmp");

	/// <summary>
	/// Creates a backup file path by appending a ".bk" suffix to the specified file path.
	/// </summary>
	/// <param name="filePath">The original file path.</param>
	/// <returns>The backup file path.</returns>
	internal static AbsoluteFilePath MakeBackupFilePath(AbsoluteFilePath filePath) => filePath.WithSuffix(".bk");

	/// <summary>
	/// Writes the specified text to the app data file.
	/// </summary>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="appData">The app data instance.</param>
	/// <param name="text">The text to write to the file.</param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="appData"/> or <paramref name="text"/> is null.</exception>
	public static void WriteText<T>(T appData, string text) where T : AppData<T>, new()
	{
		Ensure.NotNull(appData);
		Ensure.NotNull(text);

		lock (AppData<T>.Lock)
		{
			EnsureDirectoryExists(appData.FilePath);

			// A symlinked settings file is written through the link, next to the file it names, so the link
			// itself is never renamed over (ktsu-dev/AppDataStorage#381).
			AbsoluteFilePath filePath = ResolveLinks(appData.FilePath);
			AbsoluteFilePath tempFilePath = MakeTempFilePath(filePath);
			AbsoluteFilePath bkFilePath = MakeBackupFilePath(filePath);
			WriteDurably(tempFilePath, text, modeSource: filePath);

			// With no main file, a backup is not a copy of anything about to be replaced: it is left over
			// from an interrupted write, and may be the only copy of the user's last good data. Deleting
			// it below would lose that data without trace, so it is archived instead.
			if (!FileSystem.File.Exists(filePath) && FileSystem.File.Exists(bkFilePath))
			{
				_ = Archive(bkFilePath, string.Empty);
			}

			FileSystem.File.Delete(bkFilePath);

			// The main file is replaced in one step rather than deleted and then moved over, so it is
			// never missing. Deleting it first also defeated ext4's auto_da_alloc, which flushes a file's
			// data only when it is renamed over an existing file (ktsu-dev/AppDataStorage#325).
			if (FileSystem.File.Exists(filePath))
			{
				FileSystem.File.Replace(tempFilePath, filePath, bkFilePath);
			}
			else
			{
				FileSystem.File.Move(tempFilePath, filePath);
			}

			FileSystem.File.Delete(bkFilePath);
		}
	}

	/// <summary>
	/// Writes <paramref name="text"/> to <paramref name="filePath"/> and flushes it to the disk before
	/// returning.
	/// </summary>
	/// <remarks>
	/// Writing alone only hands the data to the OS cache. File systems such as NTFS and ext4 journal
	/// metadata but not file data, so the rename that follows can reach the disk before the content
	/// does, and a power loss or OS crash in between leaves the settings file empty
	/// (ktsu-dev/AppDataStorage#325).
	/// </remarks>
	/// <param name="filePath">The file to write.</param>
	/// <param name="text">The text to write.</param>
	/// <param name="modeSource">The file whose Unix permissions <paramref name="filePath"/> takes, if it exists.</param>
	private static void WriteDurably(AbsoluteFilePath filePath, string text, AbsoluteFilePath modeSource)
	{
		using FileSystemStream stream = CreateForWriting(filePath, modeSource);

		// The umask can only narrow the create mode, so the exact mode is set once the file exists. This never
		// makes it wider than the settings file, and the disposal above covers a failure here.
		CopyUnixFileMode(modeSource, filePath);
		using (StreamWriter writer = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true))
		{
			writer.Write(text);
		}

		stream.Flush(flushToDisk: true);
	}

	/// <summary>
	/// Creates <paramref name="filePath"/> for writing, with the Unix permissions of
	/// <paramref name="modeSource"/> from the moment it exists, when <paramref name="modeSource"/> exists and
	/// the platform has them.
	/// </summary>
	/// <remarks>
	/// A save writes a new file and renames it over the settings file, so the settings file would otherwise
	/// take the new file's default mode (0666 less the umask, usually 0644). A file the user restricted to
	/// 0600 because it holds a token would become readable by every account after the next save
	/// (ktsu-dev/AppDataStorage#380).
	/// <para>
	/// The mode is given at creation, not applied afterwards: Unix checks permissions when a file is opened,
	/// so another account that opened a more permissive file in the meantime could read everything later
	/// written through it. For the same reason a stale <c>.tmp</c> from an interrupted save is deleted rather
	/// than truncated, and the new one is created with <see cref="FileMode.CreateNew"/>, so a file someone
	/// else put there in between is refused rather than written to.
	/// </para>
	/// <para>
	/// Windows needs nothing here: <c>File.Replace</c> keeps the replaced file's attributes and ACLs. The file
	/// system abstraction has the Unix mode APIs from .NET 8 on, so the .NET 7 and netstandard builds keep
	/// the default mode.
	/// </para>
	/// </remarks>
	/// <param name="filePath">The file to create.</param>
	/// <param name="modeSource">The file whose permissions <paramref name="filePath"/> takes.</param>
	/// <returns>A stream that writes to the new file.</returns>
	private static FileSystemStream CreateForWriting(AbsoluteFilePath filePath, AbsoluteFilePath modeSource)
	{
#if NET8_0_OR_GREATER
		if (!OperatingSystem.IsWindows() && FileSystem.File.Exists(modeSource))
		{
			UnixFileMode mode = FileSystem.File.GetUnixFileMode(modeSource);
			FileSystem.File.Delete(filePath);
			return FileSystem.FileStream.New(filePath, new FileStreamOptions
			{
				Mode = FileMode.CreateNew,
				Access = FileAccess.Write,
				Share = FileShare.None,
				UnixCreateMode = mode,
			});
		}
#else
		_ = modeSource;
#endif

		return FileSystem.FileStream.New(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
	}

	/// <summary>
	/// Gives <paramref name="destination"/> exactly the Unix permissions of <paramref name="source"/>, when
	/// <paramref name="source"/> exists and the platform has them.
	/// </summary>
	/// <param name="source">The file whose permissions are copied.</param>
	/// <param name="destination">The file that receives them.</param>
	private static void CopyUnixFileMode(AbsoluteFilePath source, AbsoluteFilePath destination)
	{
#if NET8_0_OR_GREATER
		if (OperatingSystem.IsWindows() || !FileSystem.File.Exists(source))
		{
			return;
		}

		FileSystem.File.SetUnixFileMode(destination, FileSystem.File.GetUnixFileMode(source));
#else
		_ = source;
		_ = destination;
#endif
	}

	/// <summary>
	/// Reads the text content from the app data file.
	/// </summary>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="appData">The app data instance.</param>
	/// <returns>The text content of the app data file.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="appData"/> is null.</exception>
	public static string ReadText<T>(T appData) where T : AppData<T>, new()
	{
		Ensure.NotNull(appData);

		lock (AppData<T>.Lock)
		{
			EnsureDirectoryExists(appData.FilePath);

			// Recovery works beside the file a symlinked settings file names, so archiving or restoring
			// never moves or replaces the link itself (ktsu-dev/AppDataStorage#381).
			AbsoluteFilePath filePath = ResolveLinks(appData.FilePath);
			try
			{
				string text = FileSystem.File.ReadAllText(filePath);
				if (!string.IsNullOrWhiteSpace(text))
				{
					return text;
				}

				// A power loss or OS crash shortly after a save can leave the main file's directory entry
				// with no data behind it. Reading that as "no settings" would let LoadOrCreate save
				// defaults over it without trace, so it is archived as unreadable and the recovery
				// candidates get their turn (ktsu-dev/AppDataStorage#325).
				_ = Archive(filePath, ".empty");
			}
			catch (FileNotFoundException)
			{
				// Fall through to the recovery candidates.
			}

			// Older versions of WriteText deleted the main file before moving the temp file into its
			// place. A process killed in that window leaves the main file gone, the temp file holding
			// the content of the save that was in flight, and the backup holding the content before
			// it. The temp file is therefore the newer of the two candidates and is tried first;
			// recovering the backup instead silently discards the newest save.
			if (TryRestoreFrom(MakeTempFilePath(filePath), filePath)
				|| TryRestoreFrom(MakeBackupFilePath(filePath), filePath))
			{
				return ReadText(appData);
			}

			return string.Empty;
		}
	}

	/// <summary>
	/// Restores <paramref name="filePath"/> from <paramref name="candidate"/> if the candidate exists
	/// and has content, then archives the candidate under a unique timestamped name.
	/// </summary>
	/// <param name="candidate">The recovery candidate to restore from.</param>
	/// <param name="filePath">The app data file path to restore.</param>
	/// <returns>True if the candidate existed, had content, and the file was restored; otherwise false.</returns>
	private static bool TryRestoreFrom(AbsoluteFilePath candidate, AbsoluteFilePath filePath)
	{
		if (!FileSystem.File.Exists(candidate))
		{
			return false;
		}

		// A power loss after WriteText's Delete of the main file but before its Move can leave the temp
		// file's directory entry with no data behind it. Restoring that would read as "no file yet", so
		// LoadOrCreate would save defaults and the next candidate, a valid backup, would never be tried.
		// The empty candidate is archived rather than restored, and the next candidate gets its turn.
		if (string.IsNullOrWhiteSpace(FileSystem.File.ReadAllText(candidate)))
		{
			_ = Archive(candidate, ".empty");
			return false;
		}

		FileSystem.File.Copy(candidate, filePath);

		// Archiving rather than deleting keeps the recovered content for inspection, and moving it
		// out of the way is what stops a candidate that turns out to be unreadable from being
		// promoted again on the next attempt: LoadOrCreate archives a file it cannot deserialize and
		// reads again, which would otherwise restore the same bad content forever.
		_ = Archive(candidate, string.Empty);
		return true;
	}

	/// <summary>
	/// Moves <paramref name="filePath"/> aside under a unique timestamped name, so its content
	/// survives without being read again in its place.
	/// </summary>
	/// <param name="filePath">The file to archive.</param>
	/// <param name="label">A suffix naming why the file was archived, such as ".corrupt", or empty.</param>
	/// <returns>The path the file was archived to.</returns>
	internal static AbsoluteFilePath Archive(AbsoluteFilePath filePath, string label)
	{
		string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
		AbsoluteFilePath archived = filePath.WithSuffix($"{label}.{timestamp}");
		int counter = 0;
		while (FileSystem.File.Exists(archived))
		{
			counter++;
			archived = filePath.WithSuffix($"{label}.{timestamp}_{counter}");
		}

		FileSystem.File.Move(filePath, archived);
		return archived;
	}

	/// <summary>
	/// Queues a save operation for the current app data instance.
	/// </summary>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="appData">The app data instance.</param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="appData"/> is null.</exception>
	public static void QueueSave<T>(this T appData) where T : AppData<T>, new()
	{
		Ensure.NotNull(appData);

		lock (AppData<T>.Lock)
		{
			appData.SaveQueuedTime = DateTime.UtcNow;
			appData.SaveQueuedTimestamp = Stopwatch.GetTimestamp();
			if (!appData.HasQueuedSave)
			{
				appData.FirstQueuedTimestamp = appData.SaveQueuedTimestamp;
			}

			appData.HasQueuedSave = true;

			// While LoadOrCreate deserializes, the instance being built may yet fail partway and be
			// dropped, so its exit hook waits until the load returns it (ktsu-dev/AppDataStorage#407).
			if (!AppData<T>.IsDeserializingForLoad)
			{
				appData.EnsureDisposeOnExit();
			}
		}
	}

	/// <summary>
	/// Saves the app data if required based on the debounce time and the last save time.
	/// </summary>
	/// <typeparam name="T">The type of the app data.</typeparam>
	/// <param name="appData">The app data instance.</param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="appData"/> is null.</exception>
	public static void SaveIfRequired<T>(this T appData) where T : AppData<T>, new()
	{
		Ensure.NotNull(appData);

		lock (AppData<T>.Lock)
		{
			//debounce the save requests and avoid saving multiple times per frame or multiple frames in a row
			// The maximum wait stops a stream of QueueSave() calls less than the debounce apart from putting
			// the save off for good (ktsu-dev/AppDataStorage#329).
			if (appData.IsSaveQueued() && (appData.IsDoubounceTimeElapsed() || appData.IsMaxWaitElapsed()))
			{
				appData.Save();
			}
		}
	}

	/// <summary>
	/// Configures the file system for testing using a factory function.
	/// This ensures each test gets an isolated filesystem instance for thread-safe testing.
	/// </summary>
	/// <param name="fileSystemFactory">Factory function that creates a new mock file system instance.</param>
	/// <exception cref="ArgumentNullException">Thrown when fileSystemFactory is null.</exception>
	/// <exception cref="InvalidOperationException">Thrown when factory doesn't produce mock/test file systems.</exception>
	/// <example>
	/// <code>
	/// // Each access gets a fresh instance:
	/// AppData.ConfigureForTesting(() => new MockFileSystem());
	///
	/// // Or with pre-configured data:
	/// AppData.ConfigureForTesting(() => new MockFileSystem(new Dictionary&lt;string, MockFileData&gt;
	/// {
	///     { "/test.txt", new MockFileData("content") }
	/// }));
	/// </code>
	/// </example>
	public static void ConfigureForTesting(Func<IFileSystem> fileSystemFactory)
	{
		Ensure.NotNull(fileSystemFactory);

		// Validate that the factory produces mock/test file systems by testing it once
		IFileSystem testInstance = fileSystemFactory();
		if (!IsTestFileSystem(testInstance))
		{
			throw new InvalidOperationException("ConfigureForTesting factory can only create mock or test file systems. Use dependency injection for production scenarios.");
		}

		FileSystemFactory = fileSystemFactory;
	}

	/// <summary>
	/// Determines whether the specified file system is a test/mock implementation.
	/// Uses robust type-based validation instead of fragile string matching.
	/// </summary>
	/// <param name="fileSystem">The file system instance to validate.</param>
	/// <returns>True if the file system is a test/mock implementation; otherwise, false.</returns>
	private static bool IsTestFileSystem(IFileSystem fileSystem)
	{
		Ensure.NotNull(fileSystem);

		Type fileSystemType = fileSystem.GetType();

		// Check if it's the standard TestableIO MockFileSystem
		if (fileSystemType.FullName == "System.IO.Abstractions.TestingHelpers.MockFileSystem")
		{
			return true;
		}

		// Check if it's in a testing/mock namespace
		string? namespaceName = fileSystemType.Namespace;
		if (!string.IsNullOrEmpty(namespaceName) &&
			(namespaceName.Contains("TestingHelpers") ||
			namespaceName.Contains("Testing") ||
			namespaceName.Contains("Mock") ||
			namespaceName.Contains("Fake") ||
			namespaceName.Contains("Stub")))
		{
			return true;
		}

		// Check if it's not the production FileSystem implementation
		if (fileSystemType.FullName == "System.IO.Abstractions.FileSystem")
		{
			return false;
		}

		// For other implementations, check the type name as fallback
		// but only accept common test naming patterns
		string typeName = fileSystemType.Name;
		return typeName.EndsWith("MockFileSystem", StringComparison.OrdinalIgnoreCase) ||
			   typeName.EndsWith("TestFileSystem", StringComparison.OrdinalIgnoreCase) ||
			   typeName.EndsWith("FakeFileSystem", StringComparison.OrdinalIgnoreCase) ||
			   typeName.EndsWith("StubFileSystem", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Clears the cached filesystem instance for the current thread, forcing the factory to create a new instance on next access.
	/// This is useful for test isolation while keeping the same factory.
	/// </summary>
	internal static void ClearCachedFileSystem() => ThreadLocalFileSystem.Value = null;

	/// <summary>
	/// Uses <paramref name="fileSystem"/> for the current thread only, until <see cref="ClearCachedFileSystem"/>
	/// is called. This lets a test observe file system calls without changing the factory other tests share.
	/// </summary>
	/// <param name="fileSystem">The test file system to use on this thread.</param>
	internal static void UseFileSystemOnThisThread(IFileSystem fileSystem) => ThreadLocalFileSystem.Value = fileSystem;

	/// <summary>
	/// Resets the filesystem to use the default system filesystem for the current thread.
	/// This should be called after tests to restore normal file system behavior.
	/// </summary>
	/// <example>
	/// <code>
	/// // In your test teardown
	/// AppData.ResetFileSystem();
	/// </code>
	/// </example>
	public static void ResetFileSystem()
	{
		FileSystemFactory = null;
		ThreadLocalFileSystem.Value = null;
	}
}

/// <summary>
/// Base class for app data storage. The app data is saved to the file system in the application data folder of the current user in a subdirectory named after the application domain.
/// </summary>
/// <typeparam name="T">The type of the app data.</typeparam>
public abstract class AppData<T>() : IDisposable where T : AppData<T>, IDisposable, new()
{
	private bool disposedValue;

	// Held so the handler can be removed again. AppDomain.CurrentDomain lives for the process, so a
	// handler closing over this instance roots it until the process ends; without a reference to the
	// exact delegate there is no way to unsubscribe, and disposing the instance would not release it.
	private EventHandler? processExitHandler;

	/// <summary>
	/// Gets a value indicating whether <see cref="LoadOrCreate(AbsoluteDirectoryPath?, RelativeDirectoryPath?, FileName?)"/>
	/// is deserializing a file on this thread. A save queued then does not hook process exit: if the file
	/// fails partway, the half-built instance is dropped, and a hook would save its half-read values at exit
	/// over the recovered file, or to the default path (ktsu-dev/AppDataStorage#407). The load hooks the
	/// instance it returns instead.
	/// </summary>
	[field: ThreadStatic]
	internal static bool IsDeserializingForLoad { get; private set; }

	/// <summary>
	/// Gets the file name for the app data file.
	/// </summary>
	internal FileName FileName => FileNameOverride ?? FileName.Create($"{typeof(T).Name.ToSnakeCase()}.json");

	internal RelativeDirectoryPath? Subdirectory { get; set; }

	internal FileName? FileNameOverride { get; set; }

	/// <summary>
	/// Gets or sets the absolute directory the app data file is stored in, or null to store it beneath <see cref="AppData.Path"/>.
	/// </summary>
	internal AbsoluteDirectoryPath? Root { get; set; }

	/// <summary>
	/// Gets the file path for the app data file.
	/// </summary>
	internal AbsoluteFilePath FilePath => Subdirectory is null
		? (Root ?? AppData.Path) / FileName
		: (Root ?? AppData.Path) / Subdirectory / FileName;

	/// <summary>
	/// Gets the current instance of the app data.
	/// </summary>
	/// <returns>The current instance of the app data.</returns>
	public static T Get() => InternalState.Value;

	/// <summary>
	/// Gets the internal state of the app data.
	/// </summary>
	/// <remarks>
	/// Publication-only, so a load that throws is retried by the next <see cref="Get"/> rather than
	/// cached and rethrown for the rest of the process. <see cref="LoadOrCreate()"/> takes the lock,
	/// so racing first calls still load one at a time, and only one result is ever published.
	/// </remarks>
	internal static Lazy<T> InternalState { get; } = new(LoadOrCreate, LazyThreadSafetyMode.PublicationOnly);

	/// <summary>
	/// Gets or sets the last save time of the app data.
	/// </summary>
	internal DateTime LastSaveTime { get; set; } = DateTime.MinValue;

	/// <summary>
	/// Gets or sets the save queued time of the app data.
	/// </summary>
	internal DateTime SaveQueuedTime { get; set; } = DateTime.MinValue;

	/// <summary>
	/// Gets or sets the <see cref="Stopwatch.GetTimestamp"/> reading taken when the save was queued.
	/// </summary>
	/// <remarks>
	/// The debounce is measured from this rather than from <see cref="SaveQueuedTime"/>, because the wall
	/// clock can be set back by an NTP correction, a manual change or a VM resume. Measured on the wall
	/// clock, the time since the queue then stays negative, and <c>SaveIfRequired</c> holds the save back
	/// for as long as the clock went back. The stopwatch only moves forward.
	/// </remarks>
	internal long SaveQueuedTimestamp { get; set; }

	/// <summary>
	/// Gets or sets the <see cref="Stopwatch.GetTimestamp"/> reading taken when the outstanding save was first
	/// queued, that is by the <c>QueueSave</c> that found no save queued. Later queues leave it alone until a
	/// <see cref="Save"/> writes the file.
	/// </summary>
	internal long FirstQueuedTimestamp { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether a save has been queued and not yet written.
	/// </summary>
	/// <remarks>
	/// This is a flag rather than a comparison of <see cref="SaveQueuedTime"/> against <see cref="LastSaveTime"/>,
	/// because two reads of <see cref="DateTime.UtcNow"/> are not guaranteed to differ. On macOS the clock
	/// advances in whole microseconds, so a <c>QueueSave</c> issued straight after a
	/// <see cref="Save"/> can read the same instant, compare as "not after the last save", and be dropped:
	/// never written by <c>SaveIfRequired</c> and not flushed on dispose either. The wall
	/// clock can also be set back, which would drop a queued save the same way. Whether a save is outstanding
	/// is a fact about the order of two calls, not about the time either one happened at.
	/// </remarks>
	internal bool HasQueuedSave { get; set; }

	/// <summary>
	/// Gets the debounce time for saving the app data.
	/// </summary>
	internal TimeSpan SaveDebounceTime { get; } = TimeSpan.FromSeconds(3);

	/// <summary>
	/// Gets the longest <c>SaveIfRequired</c> holds back a queued save, measured from when it was first queued,
	/// however often <c>QueueSave</c> is called again in the meantime.
	/// </summary>
	internal TimeSpan SaveMaxWaitTime { get; } = TimeSpan.FromSeconds(15);

	/// <summary>
	/// Gets a value indicating whether this instance has been registered for disposal when the process exits.
	/// </summary>
	internal bool IsDisposeRegistered { get; private set; }

	/// <summary>
	/// Gets the lock object used for synchronizing access to the app data.
	/// </summary>
#if NET9_0_OR_GREATER
	[JsonIgnore]
	public static Lock Lock { get; } = new();
#else
	[JsonIgnore]
	public static object Lock { get; } = new();
#endif

	internal bool IsSaveQueued()
	{
		lock (Lock)
		{
			return HasQueuedSave;
		}
	}

	internal bool IsMaxWaitElapsed()
	{
		lock (Lock)
		{
			double elapsedSeconds = (double)(Stopwatch.GetTimestamp() - FirstQueuedTimestamp) / Stopwatch.Frequency;
			return elapsedSeconds > SaveMaxWaitTime.TotalSeconds;
		}
	}

	internal bool IsDoubounceTimeElapsed()
	{
		lock (Lock)
		{
			double elapsedSeconds = (double)(Stopwatch.GetTimestamp() - SaveQueuedTimestamp) / Stopwatch.Frequency;
			return elapsedSeconds > SaveDebounceTime.TotalSeconds;
		}
	}

	/// <summary>
	/// Saves the app data to the file system. If the file already exists, it is backed up first in case the save fails the original file is not lost.
	/// </summary>
	/// <exception cref="JsonException">
	/// Thrown, before anything is written, when the saved file could not be loaded again, such as for a
	/// dictionary key that starts with <c>$</c>. The file on disk keeps its last good contents.
	/// </exception>
	public void Save()
	{
		lock (Lock)
		{
			AppData.ClaimFile<T>(FilePath);
			string jsonString = JsonSerializer.Serialize(this, typeof(T), AppData.JsonSerializerOptions);
			AppData.EnsureReadsBack<T>(jsonString);
			AppData.WriteText((T)this, jsonString);
			LastSaveTime = DateTime.UtcNow;
			HasQueuedSave = false;
		}
	}

	/// <summary>
	/// Gets a value indicating whether this is the instance <see cref="Get"/> returns.
	/// </summary>
	private bool IsGetSingleton => InternalState.IsValueCreated && ReferenceEquals(InternalState.Value, this);

	/// <summary>
	/// Ensures that the app data instance is disposed when the application exits.
	/// Dispose will save the app data if an outstanding save is queued.
	/// </summary>
	internal void EnsureDisposeOnExit()
	{
		lock (Lock)
		{
			if (!IsDisposeRegistered)
			{
				IsDisposeRegistered = true;
				processExitHandler = (sender, e) => OnProcessExit();
				AppDomain.CurrentDomain.ProcessExit += processExitHandler;
			}
		}
	}

	/// <summary>
	/// The process-exit callback: disposes the instance, saving it if a save is queued. A failed save is
	/// reported through <see cref="Trace"/> rather than thrown: <see cref="AppDomain.ProcessExit"/> is one
	/// multicast delegate, so an exception here would crash the process and skip the handlers of every
	/// instance registered after this one (ktsu-dev/AppDataStorage#352). An explicit <see cref="Dispose()"/>
	/// still throws.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any exception escaping a ProcessExit handler crashes the process and drops the other instances' saves.")]
	internal void OnProcessExit()
	{
		try
		{
			Dispose();
		}
		catch (Exception ex)
		{
			Trace.TraceError($"{typeof(T).Name}: the queued save could not be written at process exit: {ex}");
		}
	}

	/// <summary>
	/// Gets a value indicating whether this instance currently holds a process-exit handler.
	/// </summary>
	internal bool IsProcessExitHooked
	{
		get
		{
			lock (Lock)
			{
				return processExitHandler is not null;
			}
		}
	}

	/// <summary>
	/// Disposes an instance that must never be written, such as the copy <see cref="AppData.EnsureReadsBack{T}"/>
	/// reads back: a queued save is dropped and its process-exit handler released, without saving.
	/// </summary>
	internal void DiscardWithoutSaving()
	{
		lock (Lock)
		{
			HasQueuedSave = false;
			Dispose(disposing: true);
		}
	}

	/// <summary>
	/// Disposes the app data instance, saving it if required.
	/// </summary>
	/// <param name="disposing">A boolean value indicating whether the method is being called from the Dispose method (true) or from a finalizer (false).</param>
	protected virtual void Dispose(bool disposing)
	{
		lock (Lock)
		{
			// Get() stays available to other consumers after this caller releases it.
			if (disposing && InternalState.IsValueCreated && ReferenceEquals(this, InternalState.Value))
			{
				if (IsSaveQueued())
				{
					Save();
				}

				return;
			}

			if (!disposedValue)
			{
				try
				{
					if (disposing && IsSaveQueued())
					{
						Save();
					}
				}
				finally
				{
					// The Get() singleton is shared by the whole process, so one consumer disposing it
					// (a `using var settings = X.Get();`, a DI container, a test fixture) must not stop
					// it saving for everyone else. Disposing it only flushes: it keeps its process-exit
					// handler and stays usable, so a later QueueSave() is still written at exit and a
					// later Dispose() still flushes (ktsu-dev/AppDataStorage#379). Keeping the handler
					// roots nothing new, because the Lazy already holds the singleton for the process.
					if (!IsGetSingleton)
					{
						// Release the process-exit root, even when the save threw, so a failed save does not
						// leave the instance rooted for its lifetime (ktsu-dev/AppDataStorage#352).
						// Unconditional rather than under `disposing`, because it touches only
						// AppDomain.CurrentDomain, which outlives every instance and is safe to reach from a
						// finalizer. IsDisposeRegistered deliberately stays true: it records that this
						// instance has been registered, and leaving it set stops a later EnsureDisposeOnExit
						// re-rooting an already-disposed instance.
						if (processExitHandler is not null)
						{
							AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
							processExitHandler = null;
						}

						disposedValue = true;
					}
				}
			}
		}
	}

	/// <summary>
	/// Disposes the app data instance, saving it if required.
	/// </summary>
	/// <remarks>
	/// Disposing the instance <see cref="Get"/> returns only writes any queued save. That instance is
	/// shared by the whole process, so it keeps working afterwards: later queued saves are still
	/// flushed when the process exits, or by another <see cref="Dispose()"/>.
	/// </remarks>
	public void Dispose()
	{
		// Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Loads the app data from the file system or creates a new instance if the file does not exist.
	/// </summary>
	/// <param name="subdirectory">The subdirectory where the app data file is located, or null to use the default location.</param>
	/// <param name="fileName">The name of the app data file, or null to use the default file name.</param>
	/// <returns>The loaded or newly created app data instance.</returns>
	public static T LoadOrCreate(RelativeDirectoryPath? subdirectory, FileName? fileName) => LoadOrCreate(root: null, subdirectory, fileName);

	/// <summary>
	/// Loads the app data from <paramref name="root"/> or creates a new instance there if the file does not exist.
	/// </summary>
	/// <remarks>
	/// The file is stored directly in <paramref name="root"/>, without the application-domain folder that
	/// <see cref="AppData.Path"/> adds. Instances of the same type loaded from different roots use different
	/// files. The instance returned is not the one <see cref="Get"/> returns, so keep a reference to it.
	/// This is a separate name rather than a <c>LoadOrCreate</c> overload because an overload taking a root
	/// and a file name would make existing <c>LoadOrCreate(null, null)</c> calls ambiguous.
	/// </remarks>
	/// <param name="root">The absolute directory where the app data file is located.</param>
	/// <param name="fileName">The name of the app data file, or null to use the default file name.</param>
	/// <returns>The loaded or newly created app data instance.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="root"/> is null.</exception>
	public static T LoadOrCreateIn(AbsoluteDirectoryPath root, FileName? fileName)
	{
		Ensure.NotNull(root);
		return LoadOrCreate(root, subdirectory: null, fileName);
	}

	/// <summary>
	/// Loads the app data from <paramref name="root"/> or creates a new instance there if the file does not exist.
	/// </summary>
	/// <inheritdoc cref="LoadOrCreateIn(AbsoluteDirectoryPath, FileName?)" path="/remarks"/>
	/// <param name="root">The absolute directory where the app data file is located.</param>
	/// <returns>The loaded or newly created app data instance.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="root"/> is null.</exception>
	public static T LoadOrCreateIn(AbsoluteDirectoryPath root) => LoadOrCreateIn(root, fileName: null);

	// Every public overload ends here, so loading, saving and recovery behave the same wherever the file lives.
	private static T LoadOrCreate(AbsoluteDirectoryPath? root, RelativeDirectoryPath? subdirectory, FileName? fileName)
	{
		lock (Lock)
		{
			T newAppData = new()
			{
				Root = root,
				Subdirectory = subdirectory,
				FileNameOverride = fileName,
			};

			AppData.ClaimFile<T>(newAppData.FilePath);
			string jsonString = AppData.ReadText(newAppData);

			if (string.IsNullOrEmpty(jsonString))
			{
				newAppData.Save();
				return newAppData;
			}

			try
			{
				bool wasDeserializingForLoad = IsDeserializingForLoad;
				IsDeserializingForLoad = true;
				try
				{
					newAppData = JsonSerializer.Deserialize<T>(AppData.WithoutSchemaProperty(jsonString), AppData.JsonSerializerOptions)
						?? throw new JsonException("Deserialized settings file to null.");
				}
				finally
				{
					IsDeserializingForLoad = wasDeserializingForLoad;
				}

				newAppData.Root = root;
				newAppData.Subdirectory = subdirectory;
				newAppData.FileNameOverride = fileName;

				// A setter that queued a save while the file was read deferred its exit hook until now.
				if (newAppData.HasQueuedSave)
				{
					newAppData.EnsureDisposeOnExit();
				}

				return newAppData;
			}
			catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or NotSupportedException)
			{
				// The file could not be read as T, whether from corruption, a hand edit or a model
				// change in an app update. Well-formed JSON can fail too: a converter passes on the
				// exception a semantic type throws for a value it rejects, such as a Windows path
				// read on Linux. It is usually the only copy of the user's data, since a
				// successful save removes the backup, so it is archived rather than deleted. The
				// retry then finds it missing and falls back to a temp or backup file, or defaults.
				_ = AppData.Archive(AppData.ResolveLinks(newAppData.FilePath), ".corrupt");
				return LoadOrCreate(root, subdirectory, fileName);
			}
		}
	}

	/// <summary>
	/// Loads the app data from the file system or creates a new instance if the file does not exist.
	/// </summary>
	/// <remarks>
	/// Every call reads the file again and returns a new instance. It is not the instance <see cref="Get"/>
	/// returns, even though both use the same file, so an edit made on one is not seen by the other and
	/// whichever saves last overwrites the file. The static <see cref="QueueSave()"/> and
	/// <see cref="SaveIfRequired()"/> act on <see cref="Get"/>, so they do not save this instance: call
	/// <see cref="AppData.QueueSave{T}(T)"/>, <see cref="AppData.SaveIfRequired{T}(T)"/>
	/// or <see cref="Save()"/> on it instead. Use <see cref="Get"/> throughout when the application wants
	/// one shared copy.
	/// </remarks>
	/// <returns>The loaded or newly created app data instance.</returns>
	public static T LoadOrCreate() => LoadOrCreate(subdirectory: null, fileName: null);

	/// <summary>
	/// Loads the app data from the file system or creates a new instance if the file does not exist.
	/// </summary>
	/// <param name="subdirectory">The subdirectory where the app data file is located, or null to use the default location.</param>
	/// <returns>The loaded or newly created app data instance.</returns>
	public static T LoadOrCreate(RelativeDirectoryPath? subdirectory) => LoadOrCreate(subdirectory, fileName: null);

	/// <summary>
	/// Loads the app data from the file system or creates a new instance if the file does not exist.
	/// </summary>
	/// <param name="fileName">The name of the app data file, or null to use the default file name.</param>
	/// <returns>The loaded or newly created app data instance.</returns>
	public static T LoadOrCreate(FileName? fileName) => LoadOrCreate(subdirectory: null, fileName);

	/// <summary>
	/// Queues a save operation for the <see cref="Get"/> singleton.
	/// </summary>
	/// <remarks>
	/// This does not save an instance returned by <see cref="LoadOrCreate()"/> or its overloads, which are
	/// separate copies. Call the instance's own <c>QueueSave()</c> for those.
	/// </remarks>
	public static void QueueSave() => Get().QueueSave();

	/// <summary>
	/// Saves the <see cref="Get"/> singleton if a save is queued and the debounce time has passed.
	/// </summary>
	/// <inheritdoc cref="QueueSave()" path="/remarks"/>
	public static void SaveIfRequired() => Get().SaveIfRequired();
}
