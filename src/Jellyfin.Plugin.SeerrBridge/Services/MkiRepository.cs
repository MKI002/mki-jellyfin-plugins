using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrBridge.Services;

public class MkiRepository
{
	private readonly IApplicationPaths _paths;

	private readonly ILogger<MkiRepository> _logger;

	private readonly object _lock = new object();

	private List<MkiPackage>? _packages;

	private DateTime _loadedAt = DateTime.MinValue;

	public MkiRepository(IApplicationPaths paths, ILogger<MkiRepository> logger)
	{
		_paths = paths;
		_logger = logger;
	}

	public IReadOnlyList<MkiPackage> Packages()
	{
		lock (_lock)
		{
			if (_packages == null || DateTime.UtcNow - _loadedAt > TimeSpan.FromMinutes(10L))
			{
				_packages = Load();
				_loadedAt = DateTime.UtcNow;
			}
			return _packages;
		}
	}

	public MkiPackage? Find(string guid)
	{
		return Packages().FirstOrDefault((MkiPackage p) => string.Equals(p.Guid.Replace("-", string.Empty), guid.Replace("-", string.Empty), StringComparison.OrdinalIgnoreCase));
	}

	private List<MkiPackage> Load()
	{
		List<MkiPackage> list = new List<MkiPackage>();
		string pluginsPath;
		try
		{
			pluginsPath = _paths.PluginsPath;
		}
		catch (Exception)
		{
			return list;
		}
		if (string.IsNullOrEmpty(pluginsPath) || !Directory.Exists(pluginsPath))
		{
			return list;
		}
		string[] directories = Directory.GetDirectories(pluginsPath);
		foreach (string text in directories)
		{
			try
			{
				string text2 = Path.Combine(text, "meta.json");
				if (!File.Exists(text2))
				{
					continue;
				}
				using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllText(text2));
				JsonElement rootElement = jsonDocument.RootElement;
				if (!string.Equals(Text(rootElement, "owner"), "MKI", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string[] files = Directory.GetFiles(text, "*.dll");
				if (files.Length != 0)
				{
					// Only an image inside the plugin's own folder is ever served, whatever meta.json points to.
					string text3 = Text(rootElement, "imagePath");
					if (!string.IsNullOrEmpty(text3))
					{
						string text4 = Path.Combine(text, Path.GetFileName(text3));
						text3 = (File.Exists(text4) ? text4 : null);
					}
					byte[] array = BuildZip(files, rootElement);
					DateTime lastWriteTimeUtc = File.GetLastWriteTimeUtc(files[0]);
					list.Add(new MkiPackage
					{
						Guid = (Text(rootElement, "guid") ?? string.Empty),
						Name = (Text(rootElement, "name") ?? Path.GetFileName(text)),
						Version = (Text(rootElement, "version") ?? "1.0.0.0"),
						Description = (Text(rootElement, "description") ?? string.Empty),
						Overview = (Text(rootElement, "overview") ?? string.Empty),
						Category = (Text(rootElement, "category") ?? "General"),
						Owner = "MKI",
						TargetAbi = (Text(rootElement, "targetAbi") ?? "12.0.0.0"),
						Changelog = (Text(rootElement, "changelog") ?? string.Empty),
						Folder = text,
						Image = text3,
						Zip = array,
						Checksum = Convert.ToHexString(MD5.HashData(array)).ToLowerInvariant(),
						UpdatedUtc = lastWriteTimeUtc
					});
				}
			}
			catch (Exception ex2)
			{
				LoggerExtensions.LogWarning((ILogger)(object)_logger, ex2, "Plugin folder {Folder} skipped", new object[1] { text });
			}
		}
		return list;
	}

	// The package gets a fresh meta.json with the plugin's public details only. The installed one is written by
	// Jellyfin and holds paths of this server.
	private static readonly string[] Fields = new string[9] { "guid", "name", "overview", "description", "owner", "category", "targetAbi", "version", "changelog" };

	private static byte[] BuildZip(string[] dlls, JsonElement meta)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (ZipArchive destination = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
		{
			foreach (string text in dlls)
			{
				destination.CreateEntryFromFile(text, Path.GetFileName(text), CompressionLevel.Optimal);
			}
			Dictionary<string, string> clean = new Dictionary<string, string>();
			foreach (string field in Fields)
			{
				string value = Text(meta, field);
				if (value != null)
				{
					clean[field] = value;
				}
			}
			ZipArchiveEntry entry = destination.CreateEntry("meta.json", CompressionLevel.Optimal);
			using Stream target = entry.Open();
			JsonSerializer.Serialize(target, clean, new JsonSerializerOptions { WriteIndented = true });
		}
		return memoryStream.ToArray();
	}

	private static string? Text(JsonElement e, string name)
	{
		if (!e.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
		{
			return null;
		}
		return value.GetString();
	}
}
