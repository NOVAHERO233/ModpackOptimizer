using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent.UI.Chat;
using Terraria.ModLoader;
using Terraria.UI.Chat;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Eliminates Vanilla ChatManager's uncompiled Regex.Split("(\n)") / dead Regex.Split("( )")
    /// allocations, avoids Regexes.Format on plain strings, and caches repeated string sizes,
    /// word splits, and plain-text snippets across frames.
    /// </summary>
    public class ChatTextOptimizerSystem : ModSystem
    {
        private delegate List<TextSnippet> OrigParseMessage(string text, Color baseColor);
        private delegate Vector2 OrigGetStringSize(DynamicSpriteFont font, string text, Vector2 baseScale, float maxWidth);
        private delegate Vector2 OrigDrawColorCodedString(
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            TextSnippet[] snippets,
            Vector2 position,
            Color baseColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            out int hoveredSnippet,
            float maxWidth,
            bool ignoreColors);
        private delegate Vector2 OrigDrawWithShadow10(
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            string text,
            Vector2 position,
            Color baseColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            float maxWidth,
            float spread);
        private delegate Vector2 OrigDrawWithShadow11(
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            string text,
            Vector2 position,
            Color baseColor,
            Color shadowColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            float maxWidth,
            float spread);

        private readonly struct SizeKey : IEquatable<SizeKey>
        {
            public readonly DynamicSpriteFont Font;
            public readonly string Text;
            public readonly float ScaleX;
            public readonly float ScaleY;
            public readonly float MaxWidth;

            public SizeKey(DynamicSpriteFont font, string text, float scaleX, float scaleY, float maxWidth)
            {
                Font = font;
                Text = text;
                ScaleX = scaleX;
                ScaleY = scaleY;
                MaxWidth = maxWidth;
            }

            public bool Equals(SizeKey other)
            {
                return ReferenceEquals(Font, other.Font) &&
                       string.Equals(Text, other.Text, StringComparison.Ordinal) &&
                       ScaleX == other.ScaleX &&
                       ScaleY == other.ScaleY &&
                       MaxWidth == other.MaxWidth;
            }

            public override bool Equals(object obj) => obj is SizeKey other && Equals(other);

            public override int GetHashCode()
            {
                return HashCode.Combine(Font, Text, ScaleX, ScaleY, MaxWidth);
            }
        }

        private readonly struct MeasureKey : IEquatable<MeasureKey>
        {
            public readonly DynamicSpriteFont Font;
            public readonly string Text;

            public MeasureKey(DynamicSpriteFont font, string text)
            {
                Font = font;
                Text = text;
            }

            public bool Equals(MeasureKey other) => ReferenceEquals(Font, other.Font) && string.Equals(Text, other.Text, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is MeasureKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Font, Text);
        }

        private readonly struct SnippetCacheKey : IEquatable<SnippetCacheKey>
        {
            public readonly string Text;
            public readonly uint PackedColor;

            public SnippetCacheKey(string text, uint packedColor)
            {
                Text = text;
                PackedColor = packedColor;
            }

            public bool Equals(SnippetCacheKey other) => PackedColor == other.PackedColor && string.Equals(Text, other.Text, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is SnippetCacheKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Text, PackedColor);
        }

        private const int MaxSizeCacheEntries = 2048;
        private const int MaxMeasureCacheEntries = 2048;
        private const int MaxSplitCacheEntries = 1024;
        private const int MaxSnippetCacheEntries = 1024;

        private static readonly Dictionary<SizeKey, Vector2> _sizeCache = new Dictionary<SizeKey, Vector2>(512);
        private static readonly Dictionary<MeasureKey, Vector2> _measureCache = new Dictionary<MeasureKey, Vector2>(512);
        private static readonly Dictionary<DynamicSpriteFont, float> _spaceWidthCache = new Dictionary<DynamicSpriteFont, float>(8);
        private static readonly Dictionary<string, string[]> _lineSplitCache = new Dictionary<string, string[]>(256, StringComparer.Ordinal);
        private static readonly Dictionary<string, string[]> _wordSplitCache = new Dictionary<string, string[]>(256, StringComparer.Ordinal);
        private static readonly Dictionary<SnippetCacheKey, TextSnippet[]> _plainSnippetCache = new Dictionary<SnippetCacheKey, TextSnippet[]>(256);

        private static uint _lastCacheClearTick;
        private static bool _inOptimizedCall;

        public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            const BindingFlags AnyPubStatic = BindingFlags.Public | BindingFlags.Static;

            MethodInfo parseMi = typeof(ChatManager).GetMethod(
                "ParseMessage",
                AnyPubStatic,
                null,
                new[] { typeof(string), typeof(Color) },
                null);
            if (parseMi != null)
            {
                MonoModHooks.Add(parseMi, HookParseMessage);
            }

            MethodInfo getSizeMi = typeof(ChatManager).GetMethod(
                "GetStringSize",
                AnyPubStatic,
                null,
                new[] { typeof(DynamicSpriteFont), typeof(string), typeof(Vector2), typeof(float) },
                null);
            if (getSizeMi != null)
            {
                MonoModHooks.Add(getSizeMi, HookGetStringSize);
            }

            MethodInfo drawCodeMi = typeof(ChatManager).GetMethod(
                "DrawColorCodedString",
                AnyPubStatic,
                null,
                new[]
                {
                    typeof(SpriteBatch),
                    typeof(DynamicSpriteFont),
                    typeof(TextSnippet[]),
                    typeof(Vector2),
                    typeof(Color),
                    typeof(float),
                    typeof(Vector2),
                    typeof(Vector2),
                    typeof(int).MakeByRefType(),
                    typeof(float),
                    typeof(bool)
                },
                null);
            if (drawCodeMi != null)
            {
                MonoModHooks.Add(drawCodeMi, HookDrawColorCodedString);
            }

            MethodInfo shadow10Mi = typeof(ChatManager).GetMethod(
                "DrawColorCodedStringWithShadow",
                AnyPubStatic,
                null,
                new[]
                {
                    typeof(SpriteBatch),
                    typeof(DynamicSpriteFont),
                    typeof(string),
                    typeof(Vector2),
                    typeof(Color),
                    typeof(float),
                    typeof(Vector2),
                    typeof(Vector2),
                    typeof(float),
                    typeof(float)
                },
                null);
            if (shadow10Mi != null)
            {
                MonoModHooks.Add(shadow10Mi, HookDrawWithShadow10);
            }

            MethodInfo shadow11Mi = typeof(ChatManager).GetMethod(
                "DrawColorCodedStringWithShadow",
                AnyPubStatic,
                null,
                new[]
                {
                    typeof(SpriteBatch),
                    typeof(DynamicSpriteFont),
                    typeof(string),
                    typeof(Vector2),
                    typeof(Color),
                    typeof(Color),
                    typeof(float),
                    typeof(Vector2),
                    typeof(Vector2),
                    typeof(float),
                    typeof(float)
                },
                null);
            if (shadow11Mi != null)
            {
                MonoModHooks.Add(shadow11Mi, HookDrawWithShadow11);
            }
        }

        public override void Unload()
        {
            ClearAllCaches();
            _spaceWidthCache.Clear();
            _inOptimizedCall = false;
        }

        public override void ClearWorld()
        {
            ClearAllCaches();
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ)
                return;

            uint now = Main.GameUpdateCount;
            if (unchecked(now - _lastCacheClearTick) >= 1200u)
            {
                _lastCacheClearTick = now;
                if (_sizeCache.Count > MaxSizeCacheEntries / 2 ||
                    _measureCache.Count > MaxMeasureCacheEntries / 2 ||
                    _plainSnippetCache.Count > MaxSnippetCacheEntries / 2)
                {
                    ClearAllCaches();
                }
            }
        }

        private static void ClearAllCaches()
        {
            _sizeCache.Clear();
            _measureCache.Clear();
            _lineSplitCache.Clear();
            _wordSplitCache.Clear();
            _plainSnippetCache.Clear();
        }

        private static bool IsEnabled()
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            return cfg == null || cfg.EnableChatTextOptimization;
        }

        private static float GetSpaceWidth(DynamicSpriteFont font)
        {
            if (!_spaceWidthCache.TryGetValue(font, out float width))
            {
                width = font.MeasureString(" ").X;
                _spaceWidthCache[font] = width;
            }
            return width;
        }

        private static Vector2 MeasureStringCached(DynamicSpriteFont font, string text)
        {
            if (string.IsNullOrEmpty(text))
                return Vector2.Zero;

            if (text.Length > 256)
                return font.MeasureString(text);

            var key = new MeasureKey(font, text);
            if (_measureCache.TryGetValue(key, out Vector2 size))
                return size;

            if (_measureCache.Count >= MaxMeasureCacheEntries)
                _measureCache.Clear();

            size = font.MeasureString(text);
            _measureCache[key] = size;
            return size;
        }

        private static string[] GetLinesCached(string text)
        {
            if (_lineSplitCache.TryGetValue(text, out string[] lines))
                return lines;

            if (_lineSplitCache.Count >= MaxSplitCacheEntries)
                _lineSplitCache.Clear();

            lines = text.Split('\n');
            _lineSplitCache[text] = lines;
            return lines;
        }

        private static string[] GetWordsCached(string line)
        {
            if (_wordSplitCache.TryGetValue(line, out string[] words))
                return words;

            if (_wordSplitCache.Count >= MaxSplitCacheEntries)
                _wordSplitCache.Clear();

            words = line.Split(' ');
            _wordSplitCache[line] = words;
            return words;
        }

        private static List<TextSnippet> HookParseMessage(OrigParseMessage orig, string text, Color baseColor)
        {
            if (!IsEnabled())
                return orig(text, baseColor);

            if (string.IsNullOrEmpty(text))
                return new List<TextSnippet>(0);

            if (text.IndexOf('[') < 0)
            {
                string clean = text.IndexOf('\r') >= 0 ? text.Replace("\r", string.Empty) : text;
                var list = new List<TextSnippet>(1);
                list.Add(new TextSnippet(clean, baseColor));
                return list;
            }

            return orig(text, baseColor);
        }

        private static Vector2 HookGetStringSize(OrigGetStringSize orig, DynamicSpriteFont font, string text, Vector2 baseScale, float maxWidth)
        {
            if (!IsEnabled() || font == null || text == null || _inOptimizedCall)
                return orig(font, text, baseScale, maxWidth);

            var key = new SizeKey(font, text, baseScale.X, baseScale.Y, maxWidth);
            if (_sizeCache.TryGetValue(key, out Vector2 cached))
                return cached;

            Vector2 result;
            if (text.IndexOf('[') < 0 && text.IndexOf('\r') < 0 && text.IndexOf('\n') < 0 && maxWidth <= 0f)
            {
                Vector2 raw = MeasureStringCached(font, text);
                result = new Vector2(raw.X * baseScale.X, raw.Y);
            }
            else
            {
                _inOptimizedCall = true;
                try
                {
                    result = orig(font, text, baseScale, maxWidth);
                }
                finally
                {
                    _inOptimizedCall = false;
                }
            }

            if (text.Length <= 512)
            {
                if (_sizeCache.Count >= MaxSizeCacheEntries)
                    _sizeCache.Clear();
                _sizeCache[key] = result;
            }

            return result;
        }

        private static Vector2 HookDrawColorCodedString(
            OrigDrawColorCodedString orig,
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            TextSnippet[] snippets,
            Vector2 position,
            Color baseColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            out int hoveredSnippet,
            float maxWidth,
            bool ignoreColors)
        {
            if (!IsEnabled() || spriteBatch == null || font == null || snippets == null)
                return orig(spriteBatch, font, snippets, position, baseColor, rotation, origin, baseScale, out hoveredSnippet, maxWidth, ignoreColors);

            int hovered = -1;
            Vector2 mouseVec = new Vector2(Main.mouseX, Main.mouseY);
            Vector2 val = position;
            Vector2 val2 = val;
            float spaceW = GetSpaceWidth(font);
            Color drawColor = baseColor;
            float num3 = 0f;

            for (int i = 0; i < snippets.Length; i++)
            {
                TextSnippet textSnippet = snippets[i];
                textSnippet.Update();
                if (!ignoreColors)
                    drawColor = textSnippet.GetVisibleColor();

                float num2 = textSnippet.Scale;
                if (textSnippet.UniqueDraw(justCheckingString: false, out Vector2 size, spriteBatch, val, drawColor, baseScale.X * num2))
                {
                    if (mouseVec.Between(val, val + size))
                        hovered = i;

                    val.X += size.X;
                    if (val.X > val2.X)
                        val2.X = val.X;
                    continue;
                }

                string snippetText = textSnippet.Text;
                if (string.IsNullOrEmpty(snippetText))
                    continue;

                // Fast single-line path: zero Split(), zero Regex.Split(), single DrawString()
                if (maxWidth <= 0f && snippetText.IndexOf('\n') < 0)
                {
                    if (num3 < num2)
                        num3 = num2;

                    spriteBatch.DrawString(font, snippetText, val, drawColor, rotation, origin, baseScale * (num2 * num2), SpriteEffects.None, 0f);
                    Vector2 measured = MeasureStringCached(font, snippetText);
                    if (mouseVec.Between(val, val + measured))
                        hovered = i;

                    val.X += measured.X * baseScale.X * num2;
                    if (val.X > val2.X)
                        val2.X = val.X;
                    continue;
                }

                // Multi-line or wrapped path with cached line/word splits (zero Regex.Split)
                string[] lines = snippetText.IndexOf('\n') >= 0 ? GetLinesCached(snippetText) : null;
                int lineCount = lines != null ? lines.Length : 1;
                Vector2 glyphScale = baseScale * (num2 * num2);

                for (int lineIdx = 0; lineIdx < lineCount; lineIdx++)
                {
                    string line = lines != null ? lines[lineIdx] : snippetText;
                    if (line.Length > 0)
                    {
                        string[] words = maxWidth > 0f && line.IndexOf(' ') >= 0 ? GetWordsCached(line) : null;
                        if (words == null)
                        {
                            if (maxWidth > 0f)
                            {
                                float wordW = MeasureStringCached(font, line).X * baseScale.X * num2;
                                if (val.X - position.X + wordW > maxWidth)
                                {
                                    val.X = position.X;
                                    val.Y += font.LineSpacing * num3 * baseScale.Y;
                                    if (val.Y > val2.Y)
                                        val2.Y = val.Y;
                                    num3 = 0f;
                                }
                            }

                            if (num3 < num2)
                                num3 = num2;

                            spriteBatch.DrawString(font, line, val, drawColor, rotation, origin, glyphScale, SpriteEffects.None, 0f);
                            Vector2 measured = MeasureStringCached(font, line);
                            if (mouseVec.Between(val, val + measured))
                                hovered = i;

                            val.X += measured.X * baseScale.X * num2;
                            if (val.X > val2.X)
                                val2.X = val.X;
                        }
                        else
                        {
                            for (int k = 0; k < words.Length; k++)
                            {
                                if (k != 0)
                                    val.X += spaceW * baseScale.X * num2;

                                string word = words[k];
                                Vector2 measured = MeasureStringCached(font, word);
                                float wordW = measured.X * baseScale.X * num2;
                                if (val.X - position.X + wordW > maxWidth)
                                {
                                    val.X = position.X;
                                    val.Y += font.LineSpacing * num3 * baseScale.Y;
                                    if (val.Y > val2.Y)
                                        val2.Y = val.Y;
                                    num3 = 0f;
                                }

                                if (num3 < num2)
                                    num3 = num2;

                                if (word.Length > 0)
                                    spriteBatch.DrawString(font, word, val, drawColor, rotation, origin, glyphScale, SpriteEffects.None, 0f);

                                if (mouseVec.Between(val, val + measured))
                                    hovered = i;

                                val.X += wordW;
                                if (val.X > val2.X)
                                    val2.X = val.X;
                            }
                        }
                    }

                    if (lineIdx + 1 < lineCount)
                    {
                        val.Y += font.LineSpacing * num3 * baseScale.Y;
                        val.X = position.X;
                        if (val.Y > val2.Y)
                            val2.Y = val.Y;
                        num3 = 0f;
                    }
                }
            }

            hoveredSnippet = hovered;
            return val2;
        }

        private static Vector2 DrawShadowInternal(
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            string text,
            Vector2 position,
            Color baseColor,
            Color shadowColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            float maxWidth,
            float spread)
        {
            // Fast plain single-line path: zero allocations, no Regex, 5 DrawString calls
            if (text.IndexOf('[') < 0 && text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0 && maxWidth <= 0f)
            {
                Vector2[] dirs = ChatManager.ShadowDirections;
                for (int i = 0; i < dirs.Length; i++)
                {
                    spriteBatch.DrawString(font, text, position + dirs[i] * spread, shadowColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
                }

                spriteBatch.DrawString(font, text, position, baseColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
                float totalW = MeasureStringCached(font, text).X * baseScale.X;
                return new Vector2(position.X + totalW, position.Y);
            }

            TextSnippet[] snippets = GetCachedSnippets(text, baseColor);
            if (snippets == null)
                return new Vector2(float.NaN, float.NaN);

            ChatManager.DrawColorCodedStringShadow(spriteBatch, font, snippets, position, shadowColor, rotation, origin, baseScale, maxWidth, spread);
            return ChatManager.DrawColorCodedString(spriteBatch, font, snippets, position, Color.White, rotation, origin, baseScale, out _, maxWidth);
        }

        private static TextSnippet[] GetCachedSnippets(string text, Color baseColor)
        {
            if (text.Length > 384)
                return null;

            var key = new SnippetCacheKey(text, baseColor.PackedValue);
            if (_plainSnippetCache.TryGetValue(key, out TextSnippet[] cached))
                return cached;

            List<TextSnippet> parsed = ChatManager.ParseMessage(text, baseColor);
            for (int i = 0; i < parsed.Count; i++)
            {
                Type st = parsed[i].GetType();
                if (st != typeof(TextSnippet) && st != typeof(PlainTagHandler.PlainSnippet))
                    return null;
            }

            TextSnippet[] arr = parsed.ToArray();
            ChatManager.ConvertNormalSnippets(arr);

            if (_plainSnippetCache.Count >= MaxSnippetCacheEntries)
                _plainSnippetCache.Clear();

            _plainSnippetCache[key] = arr;
            return arr;
        }

        private static Vector2 HookDrawWithShadow10(
            OrigDrawWithShadow10 orig,
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            string text,
            Vector2 position,
            Color baseColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            float maxWidth,
            float spread)
        {
            if (!IsEnabled() || spriteBatch == null || font == null || string.IsNullOrEmpty(text))
                return orig(spriteBatch, font, text, position, baseColor, rotation, origin, baseScale, maxWidth, spread);

            Color shadowColor = new Color(0, 0, 0, baseColor.A);
            Vector2 res = DrawShadowInternal(spriteBatch, font, text, position, baseColor, shadowColor, rotation, origin, baseScale, maxWidth, spread);
            if (!float.IsNaN(res.X))
                return res;

            return orig(spriteBatch, font, text, position, baseColor, rotation, origin, baseScale, maxWidth, spread);
        }

        private static Vector2 HookDrawWithShadow11(
            OrigDrawWithShadow11 orig,
            SpriteBatch spriteBatch,
            DynamicSpriteFont font,
            string text,
            Vector2 position,
            Color baseColor,
            Color shadowColor,
            float rotation,
            Vector2 origin,
            Vector2 baseScale,
            float maxWidth,
            float spread)
        {
            if (!IsEnabled() || spriteBatch == null || font == null || string.IsNullOrEmpty(text))
                return orig(spriteBatch, font, text, position, baseColor, shadowColor, rotation, origin, baseScale, maxWidth, spread);

            Vector2 res = DrawShadowInternal(spriteBatch, font, text, position, baseColor, shadowColor, rotation, origin, baseScale, maxWidth, spread);
            if (!float.IsNaN(res.X))
                return res;

            return orig(spriteBatch, font, text, position, baseColor, shadowColor, rotation, origin, baseScale, maxWidth, spread);
        }
    }
}
