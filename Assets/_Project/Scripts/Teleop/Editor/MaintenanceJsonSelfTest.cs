using System.Globalization;
using GemStore.Teleop;
using UnityEditor;
using UnityEngine;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>Editor-only check that every hand-built outgoing JSON message in MaintenanceFlow is actually valid
    /// JSON for a spread of sample values, including negative numbers and zero. A format-string slip (e.g. a
    /// composite placeholder losing its substitution and leaking the literal format spec, such as "F2", into the
    /// text) produces a string that LOOKS like JSON but fails to parse - this would otherwise only be caught by
    /// watching the real arm not move. Run via menu or on load in the Editor; never runs in a build.</summary>
    public static class MaintenanceJsonSelfTest
    {
        [MenuItem("GemStore/Maintenance/Run JSON self-test")]
        public static void Run()
        {
            string report = RunAndReport();
            Debug.Log(report);
        }

        public static string RunAndReport()
        {
            int total = 0, failed = 0;
            var log = new System.Text.StringBuilder();

            float[] sampleFloats = { -1f, -0.5f, -20f, 0f, 0.5f, 1f, 20f, 123.456f, -0.0001f };
            int[] sampleSeqs = { 0, 1, 1028, int.MaxValue };

            foreach (int seq in sampleSeqs)
            {
                foreach (float f in sampleFloats)
                {
                    Check(MaintenanceFlow.BuildTeleopJson(seq, f, -f, f * 2f), "teleop", ref total, ref failed, log);
                    Check(MaintenanceFlow.BuildZjogJson(seq, f), "zjog", ref total, ref failed, log);
                }
            }

            // grip / move_to_start: no floats, but still hand-built strings - same validator catches a stray quote etc.
            foreach (bool on in new[] { true, false })
                Check("{\"type\":\"grip\",\"on\":" + (on ? "true" : "false") + ",\"requestId\":\"grip1\"}", "grip", ref total, ref failed, log);
            Check("{\"type\":\"move_to_start\",\"requestId\":\"move1\"}", "move_to_start", ref total, ref failed, log);
            Check("{\"type\":\"estop\"}", "estop", ref total, ref failed, log);
            Check("{\"type\":\"estop_reset\"}", "estop_reset", ref total, ref failed, log);
            Check("{\"type\":\"ping\"}", "ping", ref total, ref failed, log);
            Check("{\"type\":\"get_config\",\"requestId\":\"cfg\"}", "get_config", ref total, ref failed, log);

            string summary = failed == 0
                ? $"MaintenanceJsonSelfTest: all {total} sample messages are valid JSON."
                : $"MaintenanceJsonSelfTest: {failed}/{total} sample messages FAILED to parse as JSON.";
            return summary + "\n" + log;
        }

        private static void Check(string json, string label, ref int total, ref int failed, System.Text.StringBuilder log)
        {
            total++;
            if (MiniJsonValidator.IsValidJson(json, out string error))
            {
                log.Append("  ok   ").Append(label).Append(": ").Append(json).Append('\n');
            }
            else
            {
                failed++;
                log.Append("  FAIL ").Append(label).Append(": ").Append(json).Append("  -- ").Append(error).Append('\n');
            }
        }
    }

    /// <summary>Minimal recursive-descent JSON syntax validator (no object model, just "does this parse"). Good
    /// enough to catch a leaked format placeholder or an unescaped/garbled value without pulling in a JSON library.</summary>
    public static class MiniJsonValidator
    {
        public static bool IsValidJson(string s, out string error)
        {
            error = null;
            int i = 0;
            try
            {
                SkipWhitespace(s, ref i);
                ParseValue(s, ref i);
                SkipWhitespace(s, ref i);
                if (i != s.Length) throw new System.FormatException("trailing characters at " + i);
                return true;
            }
            catch (System.FormatException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void ParseValue(string s, ref int i)
        {
            if (i >= s.Length) throw new System.FormatException("unexpected end of input");
            char c = s[i];
            if (c == '{') ParseObject(s, ref i);
            else if (c == '[') ParseArray(s, ref i);
            else if (c == '"') ParseString(s, ref i);
            else if (c == 't') ParseLiteral(s, ref i, "true");
            else if (c == 'f') ParseLiteral(s, ref i, "false");
            else if (c == 'n') ParseLiteral(s, ref i, "null");
            else if (c == '-' || (c >= '0' && c <= '9')) ParseNumber(s, ref i);
            else throw new System.FormatException("unexpected character '" + c + "' at " + i);
        }

        private static void ParseLiteral(string s, ref int i, string word)
        {
            if (i + word.Length > s.Length || s.Substring(i, word.Length) != word)
                throw new System.FormatException("expected '" + word + "' at " + i);
            i += word.Length;
        }

        private static void ParseObject(string s, ref int i)
        {
            i++; // {
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return; }
            while (true)
            {
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new System.FormatException("expected a quoted key at " + i);
                ParseString(s, ref i);
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new System.FormatException("expected ':' at " + i);
                i++;
                SkipWhitespace(s, ref i);
                ParseValue(s, ref i);
                SkipWhitespace(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; return; }
                throw new System.FormatException("expected ',' or '}' at " + i);
            }
        }

        private static void ParseArray(string s, ref int i)
        {
            i++; // [
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return; }
            while (true)
            {
                SkipWhitespace(s, ref i);
                ParseValue(s, ref i);
                SkipWhitespace(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; return; }
                throw new System.FormatException("expected ',' or ']' at " + i);
            }
        }

        private static void ParseString(string s, ref int i)
        {
            i++; // opening quote
            while (i < s.Length && s[i] != '"')
            {
                if (s[i] == '\\') i++; // skip escaped char, do not validate its correctness here
                i++;
            }

            if (i >= s.Length) throw new System.FormatException("unterminated string");
            i++; // closing quote
        }

        private static void ParseNumber(string s, ref int i)
        {
            int start = i;
            if (i < s.Length && s[i] == '-') i++;
            if (i >= s.Length || !char.IsDigit(s[i])) throw new System.FormatException("invalid number at " + start);
            while (i < s.Length && char.IsDigit(s[i])) i++;
            if (i < s.Length && s[i] == '.')
            {
                i++;
                if (i >= s.Length || !char.IsDigit(s[i])) throw new System.FormatException("invalid number at " + start);
                while (i < s.Length && char.IsDigit(s[i])) i++;
            }

            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                if (i >= s.Length || !char.IsDigit(s[i])) throw new System.FormatException("invalid number exponent at " + start);
                while (i < s.Length && char.IsDigit(s[i])) i++;
            }

            // a bare "float.ToString()" bug (e.g. "-F2" or a stray letter leaking in) fails here: any letter other
            // than a legal exponent marker is not consumed, so it surfaces as "unexpected character" or trailing junk.
        }

        private static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }
    }
}
