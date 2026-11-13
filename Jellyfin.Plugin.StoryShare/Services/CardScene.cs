using Jellyfin.Plugin.StoryShare.Configuration;
using SkiaSharp;

namespace Jellyfin.Plugin.StoryShare.Services;

/// <summary>
/// Everything needed to draw one card, prepared once. <see cref="Draw"/> may be
/// called repeatedly with a phase in [0,1) to produce a seamless loop, which is
/// what makes the animated version cheap: the artwork, the expensive background
/// blur and the laid-out text are all prepared a single time and reused.
///
/// Only three things ever move — the background pans, the artwork pushes in (or
/// spins, on Vinyl) and a light sweep crosses it. Everything else is baked flat
/// into <see cref="DecorLayer"/> (drawn under the artwork) and
/// <see cref="TextLayer"/> (drawn over it).
///
/// <see cref="Animation"/> chooses how the card moves; every one of them has to be
/// back where it started at phase 1, or the video jumps at the loop point.
/// </summary>
internal sealed class CardScene : IDisposable
{
    public required CardTheme Theme { get; init; }

    public required Palette Palette { get; init; }

    public required SKImage TextLayer { get; init; }

    public SKBitmap? Art { get; init; }

    public SKBitmap? Backdrop { get; init; }

    public SKImage? ArtImage { get; init; }

    /// <summary>Blurred, oversized backdrop. Null means the flat gradient is used instead.</summary>
    public SKImage? BackgroundLayer { get; init; }

    /// <summary>Scales the photographic background's scrim; Review lowers it to keep the blur's colour.</summary>
    public float BackgroundScrim { get; init; } = 1f;

    /// <summary>Static decoration drawn beneath the artwork — the record's base, the fanned-out stack.</summary>
    public SKImage? DecorLayer { get; init; }

    /// <summary>
    /// Vector decoration drawn beneath the artwork, every frame, inside the tilt.
    ///
    /// Anything with a hard straight edge belongs here rather than in a baked layer:
    /// a rotated bitmap is resampled, and even with linear filtering its edges soften
    /// or stair-step. Redrawing the shape under the same transform keeps it crisp,
    /// and simple geometry is cheap enough to repeat per frame.
    /// </summary>
    public Action<SKCanvas>? DrawUnderArt { get; init; }

    /// <summary>Cheap geometry drawn per frame over the artwork, used by Vibe Meter fills.</summary>
    public Action<SKCanvas, float>? DrawDynamicOverlay { get; init; }

    private bool _videoMode;

    public void SetVideoMode() => _videoMode = true;

    /// <summary>Baked layer drawn over the artwork but still inside the tilt.</summary>
    public SKImage? TiltedOverlay { get; init; }

    public SKImage? ShadowLayer { get; init; }

    public SKRect ArtRect { get; init; }

    /// <summary>
    /// Blurred bed painted across <see cref="ArtRect"/> when the cover is too
    /// different in shape to crop into it — see <see cref="ArtInner"/>. Null means
    /// the cover fills the window on its own and is cropped to fit, as before.
    /// </summary>
    public SKImage? ArtFill { get; private set; }

    /// <summary>
    /// Where the whole cover is drawn inside <see cref="ArtRect"/> when
    /// <see cref="ArtFill"/> is set: the largest centred box with the artwork's own
    /// aspect. A polaroid's print is square and a vinyl's label is a circle, and a
    /// 2:3 poster cropped into one keeps a middle strip with neither the title nor
    /// the faces in it.
    /// </summary>
    public SKRect ArtInner { get; private set; }

    public float ArtCorner { get; init; } = 28f;

    /// <summary>
    /// Clip for the artwork when a single corner radius will not describe it — the
    /// ticket's plate is rounded along the top, where it meets the stock's own
    /// corners, and square along the bottom where the printing begins.
    /// </summary>
    public SKRoundRect? ArtClip { get; init; }

    /// <summary>
    /// Where a vertical crop takes its slice from: 0.5 is centred, lower is nearer
    /// the top. A poster cropped to a wide window loses its top and bottom equally,
    /// and the faces are almost always in the upper half.
    /// </summary>
    public float ArtBiasY { get; init; } = 0.5f;

    /// <summary>
    /// Always crop the cover to fill its window, however different the two shapes
    /// are — the opposite of what <see cref="Prepare"/> does by default. Full bleed
    /// and Ticket both mean "the picture is the surface": setting a whole cover
    /// inside the window with a blurred bed behind it is precisely the look they
    /// exist to avoid.
    /// </summary>
    public bool FillWindow { get; init; }

    /// <summary>Vibe Meter keeps its cover still while only its bars load.</summary>
    public bool AnimateArtwork { get; init; } = true;

    /// <summary>Show the complete cover inside the panel instead of cropping it.</summary>
    public bool ContainArtwork { get; init; }

    /// <summary>Fraction of the clip used to fill Vibe Meter before holding.</summary>
    public float MeterFillFraction { get; init; } = 1f;

    /// <summary>Corner radius equal to half the side turns the clip into a circle.</summary>
    public bool ArtBorder { get; init; } = true;

    /// <summary>Override for the cover's hairline. Defaults to the accent colour.</summary>
    public SKColor? ArtBorderColor { get; init; }

    public bool Sweep { get; init; } = true;

    /// <summary>Rotate the artwork a full turn per loop, rather than pushing in.</summary>
    public bool Spin { get; init; }

    /// <summary>How the card moves in the video. Stills are always drawn at phase 0.</summary>
    public CardAnimation Animation { get; private set; } = CardAnimation.Auto;

    /// <summary>Degrees the decor layer and artwork are rotated by together.</summary>
    public float Tilt { get; init; }

    public SKPoint TiltPivot { get; init; }

    /// <summary>
    /// Second pass over a freshly built scene, so every style gets this without a
    /// line of its own: settles how the card moves, and decides whether the cover
    /// can be cropped into its window or has to be set whole inside it.
    ///
    /// Spinning styles are left alone — Vinyl's window is a circle, and a cover
    /// fitted inside one would be a rectangle turning behind a round hole — as are
    /// the styles that ask to <see cref="FillWindow"/>.
    /// </summary>
    public void Prepare(CardAnimation animation)
    {
        Animation = animation;

        if (ContainArtwork && Art is not null && !ArtRect.IsEmpty)
        {
            ArtInner = Card.ContainRect(Art, ArtRect, 0.96f);
            return;
        }

        if (Art is null
            || ArtRect.IsEmpty
            || Spin
            || FillWindow
            || Card.AspectMismatch(Art, ArtRect) <= Card.FitThreshold)
        {
            return;
        }

        // The margin is what the push-in grows into, so the cover is never clipped
        // by its own animation.
        ArtInner = Card.ContainRect(Art, ArtRect, 0.94f);
        ArtFill = BuildArtFill(Art, ArtRect);
    }

    /// <summary>
    /// The blurred bed behind a fitted cover: the same artwork, cropped to fill the
    /// window and pushed back so the sharp copy in front of it reads as the subject.
    /// Baked, because the blur is far too expensive to repeat per frame.
    /// </summary>
    private static SKImage BuildArtFill(SKBitmap art, SKRect window)
    {
        var width = Math.Max(1, (int)MathF.Ceiling(window.Width));
        var height = Math.Max(1, (int)MathF.Ceiling(window.Height));

        using var surface = SKSurface.Create(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(0x14, 0x15, 0x18));

        var dest = new SKRect(0, 0, width, height);
        using (var image = SKImage.FromBitmap(art))
        using (var paint = new SKPaint
        {
            ImageFilter = SKImageFilter.CreateBlur(34f, 34f, SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawImage(image, Card.CoverSourceRect(art, dest), dest, Card.Sampling, paint);
        }

        using (var scrim = new SKPaint { Color = new SKColor(0, 0, 0, 110) })
        {
            canvas.DrawRect(dest, scrim);
        }

        return surface.Snapshot();
    }

    public void Draw(SKCanvas canvas, float phase)
    {
        // Sinusoidal easing: 0 -> 1 -> 0 across the loop, so the last frame lands
        // exactly where the first began and the video cycles without a jump.
        var swell = (1f - MathF.Cos(2f * MathF.PI * phase)) / 2f;

        // Pulse beats twice per loop. Still a whole number of cycles, so it also
        // meets itself at the seam.
        var beat = (1f - MathF.Cos(4f * MathF.PI * phase)) / 2f;
        var artSwell = Animation == CardAnimation.Pulse ? beat : swell;

        canvas.Clear(SKColors.Black);
        DrawBackground(canvas, phase);

        // Float slides the whole object — paper, ticket, shell and the cover inside
        // it — rather than the artwork alone, which would slide a photo out of the
        // frame that is meant to be holding it. Whole pixels only: a fractional
        // translation resamples every baked layer, and Ticket and Crate are baked
        // precisely because their straight edges land on whole pixels.
        var drift = Drift(phase);
        var floating = drift != SKPoint.Empty;
        if (floating)
        {
            canvas.Save();
            canvas.Translate(drift.X, drift.Y);
        }

        var tilted = MathF.Abs(Tilt) > 0.01f;
        if (tilted)
        {
            canvas.Save();
            canvas.RotateDegrees(Tilt, TiltPivot.X, TiltPivot.Y);
        }

        // Behind everything the card is made of, not just behind the artwork: the
        // ticket and the polaroid are opaque stock, and a glow drawn on top of one
        // washes the whole card pale instead of lighting it from behind.
        //
        // A card whose artwork covers the whole canvas has no behind to light, so it
        // takes the wash after the picture instead — see DrawPulseWash.
        if (!ArtRect.IsEmpty && Animation == CardAnimation.Pulse && !FillsCanvas)
        {
            DrawPulseGlow(canvas, beat);
        }

        // Linear rather than the default nearest sampling: under the tilt these
        // layers are resampled, and nearest turns every edge into a staircase.
        if (DecorLayer is not null)
        {
            canvas.DrawImage(DecorLayer, 0, 0, Card.FrameSampling);
        }

        DrawUnderArt?.Invoke(canvas);

        if (!ArtRect.IsEmpty && Art is not null)
        {
            DrawArtPanel(canvas, artSwell, phase);
        }

        if (Animation == CardAnimation.Pulse && FillsCanvas)
        {
            DrawPulseWash(canvas, beat);
        }

        if (TiltedOverlay is not null)
        {
            canvas.DrawImage(TiltedOverlay, 0, 0, Card.FrameSampling);
        }

        if (tilted)
        {
            canvas.Restore();
        }

        if (floating)
        {
            canvas.Restore();
        }

        canvas.DrawImage(TextLayer, 0, 0, Card.FrameSampling);

        // Vibe Meter is a one-way loading animation. It reaches the selected
        // values and stays there; it must not visibly reverse before the clip ends.
        var meterProgress = Math.Clamp(phase / MeterFillFraction, 0f, 1f);
        DrawDynamicOverlay?.Invoke(canvas, _videoMode ? meterProgress : 1f);
    }

    /// <summary>
    /// Float's path: a figure of eight, one cycle across and two up and down. Both
    /// terms are sines of a whole number of turns, so the offset is exactly zero at
    /// phase 0 and again at phase 1.
    /// </summary>
    private SKPoint Drift(float phase)
    {
        if (Animation != CardAnimation.Float)
        {
            return SKPoint.Empty;
        }

        var angle = 2f * MathF.PI * phase;
        return new SKPoint(
            MathF.Round(18f * MathF.Sin(angle)),
            MathF.Round(12f * MathF.Sin(2f * angle)));
    }

    /// <summary>
    /// A breath of accent light behind the panel, in time with the beat. It fades to
    /// nothing at the bottom of the beat, which is also phase 0 — so a still card
    /// looks the same whichever animation is selected, and the dialog cannot preview
    /// one picture and share another.
    /// </summary>
    private void DrawPulseGlow(SKCanvas canvas, float beat)
    {
        if (beat <= 0.002f)
        {
            return;
        }

        var center = new SKPoint(ArtRect.MidX, ArtRect.MidY);
        // Wider than the artwork on purpose: on the styles that print the cover on
        // opaque stock, the only part of this that is ever seen is the part that
        // reaches past the card's own edges.
        var radius = MathF.Max(ArtRect.Width, ArtRect.Height) * (1.05f + (0.12f * beat));
        var alpha = (byte)(150 * beat);

        using var glow = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateRadialGradient(
                center,
                radius,
                new[] { Palette.Accent.WithAlpha(alpha), Palette.Accent.WithAlpha(0) },
                new[] { 0.35f, 1f },
                SKShaderTileMode.Clamp)
        };

        canvas.DrawCircle(center, radius, glow);
    }

    /// <summary>
    /// True when the artwork covers the canvas outright, so there is no card sitting
    /// on a background — it <em>is</em> the background. Full bleed overscans its
    /// window past every edge, which is what lets Float slide it without ever
    /// showing black.
    /// </summary>
    private bool FillsCanvas =>
        ArtRect.Left <= 0f && ArtRect.Top <= 0f
        && ArtRect.Right >= Card.Width && ArtRect.Bottom >= Card.Height;

    /// <summary>
    /// Pulse, for a card the artwork covers completely. The glow version lights the
    /// card from behind, and behind a picture that reaches every edge is nowhere at
    /// all — so the beat is a breath of accent light across the picture instead.
    /// Like the glow it is nothing at the bottom of the beat, which is phase 0, so
    /// the still is unchanged whichever animation is chosen.
    /// </summary>
    private void DrawPulseWash(SKCanvas canvas, float beat)
    {
        if (beat <= 0.002f)
        {
            return;
        }

        var full = new SKRect(0, 0, Card.Width, Card.Height);
        var alpha = (byte)(52 * beat);

        using var wash = new SKPaint
        {
            BlendMode = SKBlendMode.Plus,
            Shader = SKShader.CreateRadialGradient(
                new SKPoint(Card.CenterX, Card.Height * 0.42f),
                Card.Height * 0.62f,
                new[] { Palette.Accent.WithAlpha(alpha), Palette.Accent.WithAlpha(0) },
                new[] { 0f, 1f },
                SKShaderTileMode.Clamp)
        };

        canvas.DrawRect(full, wash);
    }

    public void Dispose()
    {
        TextLayer.Dispose();
        BackgroundLayer?.Dispose();
        DecorLayer?.Dispose();
        TiltedOverlay?.Dispose();
        ArtImage?.Dispose();
        ArtFill?.Dispose();
        ShadowLayer?.Dispose();
        ArtClip?.Dispose();
        Art?.Dispose();
        Backdrop?.Dispose();
    }

    private void DrawBackground(SKCanvas canvas, float phase)
    {
        var full = new SKRect(0, 0, Card.Width, Card.Height);
        var background = Palette.Background;

        if (BackgroundLayer is null)
        {
            using (var paint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(0, Card.Height),
                    new[] { background.Top, background.Mid, background.Bottom },
                    new[] { 0f, 0.5f, 1f },
                    SKShaderTileMode.Clamp)
            })
            {
                canvas.DrawRect(full, paint);
            }

            // A flat ramp alone reads as a wall; the vignette gives the card a centre.
            using var vignette = new SKPaint
            {
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(Card.CenterX, Card.Height * 0.45f),
                    Card.Height * 0.62f,
                    new[] { background.Bottom.WithAlpha(0), background.Bottom.WithAlpha(110) },
                    new[] { 0.45f, 1f },
                    SKShaderTileMode.Clamp)
            };
            canvas.DrawRect(full, vignette);
            return;
        }

        // Pan and zoom within the oversized layer. The backdrop drifts downward
        // while the cover pushes in, which reads as depth rather than wobble.
        var swell = (1f - MathF.Cos(2f * MathF.PI * phase)) / 2f;
        var layerRect = new SKRect(0, 0, BackgroundLayer.Width, BackgroundLayer.Height);
        var zoom = Card.BackgroundOversample * (1f + (0.06f * swell));
        var drift = (layerRect.Height - (layerRect.Height / zoom)) * 0.22f * MathF.Cos(2f * MathF.PI * phase);
        var source = Card.Inset(layerRect, zoom, drift);

        canvas.DrawImage(BackgroundLayer, source, full, Card.FrameSampling, null);

        // Heavy, because this backdrop is only ever a blurred bed for a card sitting
        // on top of it. Full bleed shows its picture sharp and edge to edge, so it
        // has no background layer at all — it draws that picture as its art panel,
        // which is what gives it the same movement every other style has.
        var scrimScale = Math.Clamp(BackgroundScrim, 0f, 1f);
        using (var scrim = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(0, Card.Height),
                new[]
                {
                    new SKColor(0, 0, 0, (byte)(190 * scrimScale)),
                    new SKColor(0, 0, 0, (byte)(150 * scrimScale)),
                    new SKColor(0, 0, 0, (byte)(225 * scrimScale))
                },
                new[] { 0f, 0.5f, 1f },
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(full, scrim);
        }

        if (background.IsAuto)
        {
            using var tint = new SKPaint
            {
                Color = Palette.Accent.WithAlpha(46),
                BlendMode = SKBlendMode.Overlay
            };
            canvas.DrawRect(full, tint);
            return;
        }

        // A chosen preset has to survive on a photographic theme too. Colour blend
        // keeps the backdrop's luminance — so the scrim still guarantees readable
        // text — while pulling its hue all the way onto the preset.
        using (var recolour = new SKPaint
        {
            Color = background.Top.WithAlpha(170),
            BlendMode = SKBlendMode.Color
        })
        {
            canvas.DrawRect(full, recolour);
        }

        using var deepen = new SKPaint { Color = background.Bottom.WithAlpha((byte)(48 * scrimScale)) };
        canvas.DrawRect(full, deepen);
    }

    private void DrawArtPanel(SKCanvas canvas, float swell, float phase)
    {
        var rounded = ArtClip ?? new SKRoundRect(ArtRect, ArtCorner);

        if (ShadowLayer is not null)
        {
            canvas.DrawImage(ShadowLayer, ArtRect.Left - Card.ShadowPad, ArtRect.Top - Card.ShadowPad);
        }

        canvas.Save();
        canvas.ClipRoundRect(rounded, antialias: true);

        if (ArtImage is not null && Art is { } art)
        {
            var cover = Card.CoverSourceRect(art, ArtRect, ArtBiasY);

            if (ContainArtwork)
            {
                using var bed = new SKPaint { Color = Palette.Background.Bottom };
                canvas.DrawRect(ArtRect, bed);
                var whole = new SKRect(0, 0, art.Width, art.Height);
                var inner = AnimateArtwork ? Card.ScaleAbout(ArtInner, 1f + (0.025f * swell)) : ArtInner;
                canvas.DrawImage(ArtImage, whole, inner, Card.FrameSampling, null);
            }
            else if (Spin)
            {
                // The clip is already a circle, and a circle is rotation-invariant,
                // so the square of artwork keeps covering it at every angle.
                canvas.Save();
                canvas.RotateDegrees(360f * phase, ArtRect.MidX, ArtRect.MidY);
                canvas.DrawImage(ArtImage, cover, ArtRect, Card.FrameSampling, null);
                canvas.Restore();
            }
            else if (ArtFill is not null)
            {
                // The window is filled by a blurred copy of the cover and the cover
                // itself is set whole inside it. The bed pushes in and the cover
                // grows into the margin left for it, so the picture is never clipped.
                var bed = new SKRect(0, 0, ArtFill.Width, ArtFill.Height);
                canvas.DrawImage(ArtFill, Card.Inset(bed, 1f + (0.06f * swell)), ArtRect, Card.FrameSampling, null);

                var inner = Card.ScaleAbout(ArtInner, 1f + (0.04f * swell));
                var whole = new SKRect(0, 0, art.Width, art.Height);
                canvas.DrawImage(ArtImage, whole, inner, Card.FrameSampling, null);

                // A hairline, because a cover set on a blurred copy of itself has no
                // edge of its own where the two are the same colour.
                using var edge = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2f,
                    IsAntialias = true,
                    Color = new SKColor(0, 0, 0, 90)
                };
                canvas.DrawRect(inner, edge);
            }
            else
            {
                // The frame stays put and the image pushes in behind it — a Ken Burns
                // move, rather than the whole panel growing.
                var source = AnimateArtwork ? Card.Inset(cover, 1f + (0.05f * swell)) : cover;
                canvas.DrawImage(ArtImage, source, ArtRect, Card.FrameSampling, null);
            }
        }

        if (Sweep)
        {
            DrawLightSweep(canvas, phase);
        }

        canvas.Restore();

        if (ArtBorder)
        {
            using var border = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                IsAntialias = true,
                Color = ArtBorderColor ?? Palette.Accent.WithAlpha(120)
            };
            canvas.DrawRoundRect(rounded, border);
        }
    }

    /// <summary>
    /// A soft diagonal gloss that crosses the artwork once per loop. It starts
    /// and ends fully outside the panel, so it never pops at the loop point.
    /// </summary>
    private void DrawLightSweep(SKCanvas canvas, float phase)
    {
        const float band = 150f;

        canvas.Save();
        canvas.RotateDegrees(18f, ArtRect.MidX, ArtRect.MidY);

        var travel = (ArtRect.Width * 1.8f) + (band * 2f);
        var x = ArtRect.MidX - (travel / 2f) + (travel * phase);

        using var shine = new SKPaint
        {
            BlendMode = SKBlendMode.Plus,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(x - band, 0),
                new SKPoint(x + band, 0),
                new[]
                {
                    SKColors.White.WithAlpha(0),
                    SKColors.White.WithAlpha(34),
                    SKColors.White.WithAlpha(0)
                },
                new[] { 0f, 0.5f, 1f },
                SKShaderTileMode.Clamp)
        };

        // Inflated so the rotated band still covers the panel's corners.
        var sweepArea = ArtRect;
        sweepArea.Inflate(ArtRect.Width, ArtRect.Height);
        canvas.DrawRect(sweepArea, shine);

        canvas.Restore();
    }
}
