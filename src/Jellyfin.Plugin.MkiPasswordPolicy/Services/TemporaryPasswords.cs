using System;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.MkiPasswordPolicy.Services;

// Readable random passwords like "Tq7m-Kp2x-Rw9z-Hf4b": no 0/O or 1/l/I to mix up, and always upper, lower, digit and symbol.
public static class TemporaryPasswords
{
	private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";

	private const string Lower = "abcdefghijkmnopqrstuvwxyz";

	private const string Digits = "23456789";

	private const string All = Upper + Lower + Digits;

	public static string Create(int minLength)
	{
		int groups = Math.Max(4, (minLength + 5) / 5);
		while (true)
		{
			var sb = new StringBuilder();
			for (int g = 0; g < groups; g++)
			{
				if (g > 0)
				{
					sb.Append('-');
				}
				for (int i = 0; i < 4; i++)
				{
					sb.Append(All[RandomNumberGenerator.GetInt32(All.Length)]);
				}
			}
			string p = sb.ToString();
			if (p.IndexOfAny(Upper.ToCharArray()) >= 0 && p.IndexOfAny(Lower.ToCharArray()) >= 0 && p.IndexOfAny(Digits.ToCharArray()) >= 0)
			{
				return p;
			}
		}
	}
}
