// Lazy on-demand tunnel loader for PS Vita (recovered/passes/VitaTunnelsLazy.cs).
//
// TunnelsManager.Awake() normally preloads Resources/RecordedTexts (an AssetDictionary referencing
// all 12 ScriptableTunnel assets, ~54.5 MiB UTF-8 -> ~72 MiB UTF-16 permanently pinned in the GC
// heap on frame 37). Each tunnel also exists individually at the root of Resources as a TextAsset
// holding an NRBF BinaryObjectString-wrapped JSON array of {"display":"...","color":"..."} pairs.
//
// On PS Vita (Radical.Runtime.Target() == "vita") or when SUPERHOT_LAZY_TUNNELS=1 is set on PC,
// this helper skips the startup preload and decodes only the requested tunnel directly from the
// TextAsset's UTF-8 bytes (never materializing a giant intermediate JSON string), keeping a
// single-entry cache so previous tunnels are eligible for GC. Zero reflection, zero BinaryFormatter.
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace SHCompat
{
    public static class VitaTunnels
    {
        static bool s_Checked;
        static bool s_Enabled;
        static string s_LastName;
        static ScriptableTunnel s_LastTunnel;

        public static bool Enabled()
        {
            if (!s_Checked)
            {
                s_Checked = true;
                string env = Environment.GetEnvironmentVariable("SUPERHOT_LAZY_TUNNELS");
                if (env == "0")
                {
                    s_Enabled = false;
                }
                else if (env == "1")
                {
                    s_Enabled = true;
                }
                else
                {
                    try { s_Enabled = string.Equals(Radical.Runtime.Target(), "vita", StringComparison.OrdinalIgnoreCase); }
                    catch { s_Enabled = false; }
                }
                if (s_Enabled)
                    Debug.Log("SHCompat.VitaTunnels: lazy on-demand tunnel loading enabled");
            }
            return s_Enabled;
        }

        public static ScriptableTunnel GetTexts(string name)
        {
            if (string.IsNullOrEmpty(name))
                return EmptyTunnel();
            if (!object.ReferenceEquals(s_LastTunnel, null) && string.Equals(s_LastName, name, StringComparison.Ordinal))
                return s_LastTunnel;

            // Drop the previous tunnel before allocating the next one so peak GC memory stays low.
            s_LastName = null;
            s_LastTunnel = null;

            TextAsset asset = Resources.Load<TextAsset>(name);
            if (asset == null)
            {
                Debug.LogWarning("SHCompat.VitaTunnels: missing TextAsset '" + name + "'");
                return EmptyTunnel();
            }

            byte[] raw = asset.bytes;
            Resources.UnloadAsset(asset);

            ScriptableTunnel tunnel = DecodeTunnel(name, raw);
            s_LastName = name;
            s_LastTunnel = tunnel;
            return tunnel;
        }

        static ScriptableTunnel EmptyTunnel()
        {
            var t = new ScriptableTunnel();
            t.frames = new string[0];
            t.color = new string[0];
            return t;
        }

        static ScriptableTunnel DecodeTunnel(string name, byte[] raw)
        {
            int pos, end;
            if (!ExtractJsonRange(raw, out pos, out end))
            {
                Debug.LogWarning("SHCompat.VitaTunnels: could not decode '" + name + "'");
                return EmptyTunnel();
            }

            var frames = new List<string>();
            var colors = new List<string>();

            while (pos < end)
            {
                SkipWhitespace(raw, ref pos, end);
                if (pos >= end) break;
                byte b = raw[pos];
                if (b == (byte)'[' || b == (byte)',' || b == (byte)']')
                {
                    pos++;
                    continue;
                }
                if (b != (byte)'{')
                {
                    pos++;
                    continue;
                }
                pos++; // '{'
                string display = string.Empty;
                string color = string.Empty;
                while (pos < end)
                {
                    SkipWhitespace(raw, ref pos, end);
                    if (pos >= end) break;
                    byte c = raw[pos];
                    if (c == (byte)'}')
                    {
                        pos++;
                        break;
                    }
                    if (c == (byte)',')
                    {
                        pos++;
                        continue;
                    }
                    if (c != (byte)'"')
                    {
                        pos++;
                        continue;
                    }
                    int keyKind = ReadKnownKey(raw, ref pos, end);
                    SkipWhitespace(raw, ref pos, end);
                    if (pos < end && raw[pos] == (byte)':') pos++;
                    SkipWhitespace(raw, ref pos, end);
                    if (pos < end && raw[pos] == (byte)'"')
                    {
                        if (keyKind == 1)
                            display = ReadJsonString(raw, ref pos, end);
                        else if (keyKind == 2)
                            color = ReadJsonString(raw, ref pos, end);
                        else
                            SkipJsonString(raw, ref pos, end);
                    }
                    else
                    {
                        SkipJsonValue(raw, ref pos, end);
                    }
                }
                frames.Add(display);
                colors.Add(color);
            }

            var tunnel = new ScriptableTunnel();
            tunnel.frames = frames.ToArray();
            tunnel.color = colors.ToArray();
            return tunnel;
        }

        static bool ExtractJsonRange(byte[] raw, out int start, out int end)
        {
            start = 0;
            end = 0;
            if (raw == null || raw.Length == 0)
                return false;
            // NRBF SerializedStreamHeader (17 bytes: 0x00, rootId=1, hdrId=-1, ver=1.0)
            // followed by BinaryObjectString (0x06, objectId=4 bytes, 7-bit-encoded UTF-8 byte length).
            if (raw.Length >= 23 && raw[0] == 0x00 && raw[17] == 0x06)
            {
                int pos = 22;
                int byteLen = 0;
                int shift = 0;
                while (pos < raw.Length && shift < 35)
                {
                    byte b = raw[pos++];
                    byteLen |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                }
                if (byteLen > 0 && pos + byteLen <= raw.Length)
                {
                    start = pos;
                    end = pos + byteLen;
                    return true;
                }
            }
            // Fallback: plain UTF-8 JSON text.
            start = 0;
            end = raw.Length;
            return true;
        }

        static void SkipWhitespace(byte[] raw, ref int pos, int end)
        {
            while (pos < end)
            {
                byte b = raw[pos];
                if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
                    break;
                pos++;
            }
        }

        // Returns 1 for "display", 2 for "color", 0 otherwise — without allocating key strings.
        static int ReadKnownKey(byte[] raw, ref int pos, int end)
        {
            pos++; // opening '"'
            int start = pos;
            while (pos < end)
            {
                byte b = raw[pos++];
                if (b == (byte)'\\')
                {
                    if (pos < end) pos++;
                    continue;
                }
                if (b == (byte)'"')
                {
                    int len = pos - 1 - start;
                    if (len == 7 &&
                        raw[start] == (byte)'d' && raw[start + 1] == (byte)'i' &&
                        raw[start + 2] == (byte)'s' && raw[start + 3] == (byte)'p' &&
                        raw[start + 4] == (byte)'l' && raw[start + 5] == (byte)'a' &&
                        raw[start + 6] == (byte)'y')
                        return 1;
                    if (len == 5 &&
                        raw[start] == (byte)'c' && raw[start + 1] == (byte)'o' &&
                        raw[start + 2] == (byte)'l' && raw[start + 3] == (byte)'o' &&
                        raw[start + 4] == (byte)'r')
                        return 2;
                    return 0;
                }
            }
            return 0;
        }

        static void SkipJsonString(byte[] raw, ref int pos, int end)
        {
            pos++; // opening '"'
            while (pos < end)
            {
                byte b = raw[pos++];
                if (b == (byte)'\\')
                {
                    if (pos < end) pos++;
                }
                else if (b == (byte)'"')
                {
                    return;
                }
            }
        }

        static string ReadJsonString(byte[] raw, ref int pos, int end)
        {
            pos++; // opening '"'
            int start = pos;
            // Fast path: no escapes (all 12 shipped SUPERHOT tunnels contain zero JSON escapes).
            while (pos < end)
            {
                byte b = raw[pos];
                if (b == (byte)'"')
                {
                    string result = Encoding.UTF8.GetString(raw, start, pos - start);
                    pos++;
                    return result;
                }
                if (b == (byte)'\\')
                    break;
                pos++;
            }
            // Escape slow path: decode the escaped UTF-8 slice and unescape.
            int scan = pos;
            while (scan < end)
            {
                byte b = raw[scan++];
                if (b == (byte)'\\')
                {
                    if (scan < end) scan++;
                }
                else if (b == (byte)'"')
                {
                    string escaped = Encoding.UTF8.GetString(raw, start, scan - 1 - start);
                    pos = scan;
                    return UnescapeJson(escaped);
                }
            }
            pos = end;
            return Encoding.UTF8.GetString(raw, start, end - start);
        }

        static string UnescapeJson(string s)
        {
            var sb = new StringBuilder(s.Length);
            int i = 0;
            int len = s.Length;
            while (i < len)
            {
                char c = s[i++];
                if (c == '\\' && i < len)
                {
                    char esc = s[i++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 <= len)
                            {
                                int code = ParseHex4(s, i);
                                if (code >= 0) sb.Append((char)code);
                                i += 4;
                            }
                            break;
                        default: sb.Append(esc); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        static int ParseHex4(string s, int pos)
        {
            int v = 0;
            for (int i = 0; i < 4; i++)
            {
                char c = s[pos + i];
                int d;
                if (c >= '0' && c <= '9') d = c - '0';
                else if (c >= 'a' && c <= 'f') d = 10 + (c - 'a');
                else if (c >= 'A' && c <= 'F') d = 10 + (c - 'A');
                else return -1;
                v = (v << 4) | d;
            }
            return v;
        }

        static void SkipJsonValue(byte[] raw, ref int pos, int end)
        {
            while (pos < end)
            {
                byte b = raw[pos];
                if (b == (byte)',' || b == (byte)'}' || b == (byte)']')
                    break;
                pos++;
            }
        }
    }
}
