using System;

/// <summary>
/// Pure URL query string parser used to read WebGL runtime overrides (e.g. ?signal=, ?autoHost=1,
/// ?autoJoin=CODE) from <c>Application.absoluteURL</c> without depending on System.Web.
/// </summary>
public static class UrlQuery
{
    public static bool TryGet(string url, string key, out string value)
    {
        value = null;
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
            return false;

        int queryStart = url.IndexOf('?');
        if (queryStart < 0 || queryStart + 1 >= url.Length)
            return false;

        int fragmentStart = url.IndexOf('#', queryStart + 1);
        string query = fragmentStart >= 0
            ? url.Substring(queryStart + 1, fragmentStart - queryStart - 1)
            : url.Substring(queryStart + 1);

        return TryGetFromPairs(query, key, out value);
    }

    public static bool TryGetFragment(string url, string key, out string value)
    {
        value = null;
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
            return false;

        int fragmentStart = url.IndexOf('#');
        if (fragmentStart < 0 || fragmentStart + 1 >= url.Length)
            return false;

        return TryGetFromPairs(url.Substring(fragmentStart + 1), key, out value);
    }

    private static bool TryGetFromPairs(string pairsString, string key, out string value)
    {
        value = null;
        string[] pairs = pairsString.Split('&');
        for (int i = 0; i < pairs.Length; i++)
        {
            string pair = pairs[i];
            if (string.IsNullOrEmpty(pair))
                continue;

            int eq = pair.IndexOf('=');
            string k = eq >= 0 ? pair.Substring(0, eq) : pair;
            if (!string.Equals(Uri.UnescapeDataString(k), key, StringComparison.OrdinalIgnoreCase))
                continue;

            string rawVal = eq >= 0 ? pair.Substring(eq + 1) : "";
            value = Uri.UnescapeDataString(rawVal.Replace('+', ' '));
            return true;
        }

        return false;
    }

    public static bool GetFlag(string url, string key)
    {
        if (!TryGet(url, key, out string value))
            return false;

        return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }
}
