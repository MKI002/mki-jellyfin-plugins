using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.MkiMergeVersions;

// Jellyfin names a version after the part of its file name that differs from the other versions, so a file called
// "Movie (2024) [Bluray-1080p][DV HDR10][AV1]-GROUP" shows up as "1080p][DV HDR10][AV1]-GROUP". This turns such a
// name into "1080p · DV HDR10 · AV1".
public static class VersionNames
{
	private const string Separator = " · ";

	// A name longer than this is not a version label; it is left alone.
	private const int MaxLength = 400;

	private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

	// What Jellyfin leaves of the part all versions share, because it cuts at the last dash or dot: "Man (2002) "
	// from "Spider-Man (2002)", "tt0066921} " from "{imdb-tt0066921}", "2010." from "The.Movie.2010.1080p".
	private static readonly Regex Shared = new Regex(@"^(?:[^\[\]{}]*?\((?:19|20)[0-9]{2}\)|(?:tt)?[0-9]+[\]}]|(?:19|20)[0-9]{2}\.)", Options);

	// "]-GROUP" at the very end.
	private static readonly Regex Group = new Regex(@"[\]}]-(?<group>[^\s\[\]{}]+)$", Options);

	private static readonly Regex DatabaseId = new Regex(@"^(?:imdb|tmdb|tvdb)(?:id)?[-=]\S+$", Options | RegexOptions.IgnoreCase);

	private static readonly Regex Edition = new Regex(@"^edition-", Options | RegexOptions.IgnoreCase);

	// Every dot or underscore, or, as "keep", a tag its dot belongs to: "H.264", "v1.10", "23.976fps", "DDP5.1", "2.39".
	private static readonly Regex Dots = new Regex(
		@"(?<keep>(?<![a-z0-9])[hx]\.26[0-9]|(?<![a-z0-9])v[0-9]{1,3}\.[0-9]{1,3}(?![0-9])|(?<![0-9])[0-9]{1,3}\.[0-9]{1,3}(?:fps|gi?b|mi?b|[mk]bps)|(?<![0-9]|ac|mp)[0-9]\.[0-9](?:\.[0-9](?![0-9a-z]))?(?![0-9])|^[0-9]{1,3}\.[0-9]{1,3}$)|[._]",
		RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

	// The names of all versions of one item, tidied. Versions that could be told apart before can still be told
	// apart afterwards; where that fails, the names come back unchanged.
	public static IReadOnlyList<string> Tidy(IReadOnlyList<string> names)
	{
		if (names.Count < 2 || names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > MaxLength))
		{
			return names;
		}
		var bare = WithoutShared(names);
		var parts = bare.Select(Split).ToList();
		// A release group every version shares says nothing about the version.
		bool sameGroup = parts.All(p => string.Equals(p.Group, parts[0].Group, StringComparison.OrdinalIgnoreCase));
		var result = new string[names.Count];
		for (int i = 0; i < result.Length; i++)
		{
			var (tags, group) = parts[i];
			if (group != null && (!sameGroup || tags.Count == 0))
			{
				tags.Add(group);
			}
			result[i] = tags.Count == 0 ? names[i] : string.Join(Separator, tags);
		}
		return Distinct(result) < Distinct(names) ? names : result;
	}

	private static int Distinct(IEnumerable<string> names) => names.Distinct(StringComparer.OrdinalIgnoreCase).Count();

	private static IReadOnlyList<string> WithoutShared(IReadOnlyList<string> names)
	{
		string shared = Shared.Match(names[0]).Value;
		return shared.Length > 0 && names.All(n => n.StartsWith(shared, StringComparison.OrdinalIgnoreCase) && n.AsSpan(shared.Length).Trim(" -").Length > 0)
			? names.Select(n => n.Substring(shared.Length)).ToList()
			: names;
	}

	private static (List<string> Tags, string Group) Split(string name)
	{
		// A file name holds no slash: what follows one is Jellyfin's own addition ("/3D", "/Bluray").
		int slash = name.IndexOf('/');
		string file = slash < 0 ? name : name.Substring(0, slash);
		string group = null;
		var match = Group.Match(file);
		if (match.Success)
		{
			group = match.Groups["group"].Value;
			file = file.Substring(0, match.Index + 1);
		}
		var tags = new List<string>();
		foreach (string piece in file.Split('[', ']', '{', '}'))
		{
			string tag = Clean(piece);
			if (tag.Length > 0)
			{
				tags.Add(tag);
			}
		}
		if (slash >= 0)
		{
			foreach (string piece in name.Substring(slash + 1).Split('/'))
			{
				string tag = piece.Trim();
				if (tag.Length > 0 && !tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
				{
					tags.Add(tag);
				}
			}
		}
		return (tags, group);
	}

	private static string Clean(string piece)
	{
		string text = piece.Trim();
		if (DatabaseId.IsMatch(text))
		{
			return string.Empty;
		}
		text = Edition.Replace(text, string.Empty);
		if (!text.Contains(' '))
		{
			// "1080p.WEB-DL.DDP5.1.H.264": dots and underscores stand in for spaces.
			text = Dots.Replace(text, m => m.Groups["keep"].Success ? m.Value : " ");
		}
		return string.Join(' ', PlainHdr(text.Split(' ', StringSplitOptions.RemoveEmptyEntries))).Trim(' ', '-', '·');
	}

	// "PQ" is the brightness curve of HDR video; Radarr writes it for HDR without HDR10 details. "HDR" says the same
	// to everyone, unless the tag already names the kind of HDR.
	private static string[] PlainHdr(string[] words)
	{
		if (!words.Any(w => w.StartsWith("HDR", StringComparison.OrdinalIgnoreCase)))
		{
			for (int i = 0; i < words.Length; i++)
			{
				if (words[i] == "PQ")
				{
					words[i] = "HDR";
				}
			}
		}
		return words;
	}
}
