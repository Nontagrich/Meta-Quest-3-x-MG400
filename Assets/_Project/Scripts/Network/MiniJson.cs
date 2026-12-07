using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace GemStore.Network
{
    /// <summary>
    /// Tiny reader for what JsonUtility cannot parse: arrays of arrays (the robot's maintenance_boundary points) and
    /// "null". Only looks for a top-level-looking "key": followed by a bracketed array; numbers are read as invariant floats.
    /// </summary>
    public static class MiniJson
    {
        /// <summary>The balanced [...] text after "key":, or null when the key is missing or its value is null / not an array.</summary>
        public static string Array(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int at = json.IndexOf("\"" + key + "\"", System.StringComparison.Ordinal);
            if (at < 0) return null;
            int colon = json.IndexOf(':', at);
            if (colon < 0) return null;
            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '[') return null;
            int depth = 0;
            for (int j = i; j < json.Length; j++)
            {
                if (json[j] == '[') depth++;
                else if (json[j] == ']' && --depth == 0) return json.Substring(i, j - i + 1);
            }

            return null;
        }

        /// <summary>Every number inside the array, flattened.</summary>
        public static List<float> Numbers(string array)
        {
            var result = new List<float>();
            if (array == null) return result;
            int i = 0;
            while (i < array.Length)
            {
                char c = array[i];
                if (c == '-' || c == '+' || c == '.' || (c >= '0' && c <= '9'))
                {
                    int start = i;
                    i++;
                    while (i < array.Length && (char.IsDigit(array[i]) || array[i] == '.' || array[i] == 'e' || array[i] == 'E' || array[i] == '-' || array[i] == '+')) i++;
                    if (float.TryParse(array.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)) result.Add(value);
                }
                else i++;
            }

            return result;
        }

        /// <summary>[[x,y],...] to points; null when the key is missing / null.</summary>
        public static List<Vector2> Pairs(string json, string key)
        {
            string array = Array(json, key);
            if (array == null) return null;
            List<float> n = Numbers(array);
            var points = new List<Vector2>();
            for (int i = 0; i + 1 < n.Count; i += 2) points.Add(new Vector2(n[i], n[i + 1]));
            return points;
        }

        /// <summary>Points as the "corners" JSON array, millimetres with two decimals.</summary>
        public static string FromPairs(IList<Vector2> points)
        {
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < points.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(points[i].x.ToString("0.##", CultureInfo.InvariantCulture)).Append(',').Append(points[i].y.ToString("0.##", CultureInfo.InvariantCulture)).Append(']');
            }

            return sb.Append(']').ToString();
        }
    }
}
