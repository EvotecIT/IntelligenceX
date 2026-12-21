using System.Collections.Generic;

namespace IntelligenceX.OpenAI.Live;

/// <summary>
/// Built-in GPT-Live output voices, as listed in the Live API session schema. Pass one to
/// <see cref="OpenAILiveSessionOptions.Voice"/>, or use <see cref="OpenAILiveSessionOptions.CustomVoiceId"/>
/// for a custom voice.
/// </summary>
public static class OpenAILiveVoices {
    /// Built-in voice <c>aabha</c>.
    public const string Aabha = "aabha";

    /// Built-in voice <c>alloy</c>.
    public const string Alloy = "alloy";

    /// Built-in voice <c>ash</c>.
    public const string Ash = "ash";

    /// Built-in voice <c>bailin</c>.
    public const string Bailin = "bailin";

    /// Built-in voice <c>ballad</c>.
    public const string Ballad = "ballad";

    /// Built-in voice <c>beacon</c>.
    public const string Beacon = "beacon";

    /// Built-in voice <c>bossa</c>.
    public const string Bossa = "bossa";

    /// Built-in voice <c>brise</c>.
    public const string Brise = "brise";

    /// Built-in voice <c>calandria</c>.
    public const string Calandria = "calandria";

    /// Built-in voice <c>cedar</c>.
    public const string Cedar = "cedar";

    /// Built-in voice <c>cinder</c>.
    public const string Cinder = "cinder";

    /// Built-in voice <c>compas</c>.
    public const string Compas = "compas";

    /// Built-in voice <c>coral</c>.
    public const string Coral = "coral";

    /// Built-in voice <c>delta</c>.
    public const string Delta = "delta";

    /// Built-in voice <c>destello</c>.
    public const string Destello = "destello";

    /// Built-in voice <c>echo</c>.
    public const string Echo = "echo";

    /// Built-in voice <c>flitz</c>.
    public const string Flitz = "flitz";

    /// Built-in voice <c>gleam</c>.
    public const string Gleam = "gleam";

    /// Built-in voice <c>halo</c>.
    public const string Halo = "halo";

    /// Built-in voice <c>harema</c>.
    public const string Harema = "harema";

    /// Built-in voice <c>hornero</c>.
    public const string Hornero = "hornero";

    /// Built-in voice <c>juni</c>.
    public const string Juni = "juni";

    /// Built-in voice <c>lino</c>.
    public const string Lino = "lino";

    /// Built-in voice <c>luciernaga</c>.
    public const string Luciernaga = "luciernaga";

    /// Built-in voice <c>marin</c>.
    public const string Marin = "marin";

    /// Built-in voice <c>meridian</c>.
    public const string Meridian = "meridian";

    /// Built-in voice <c>nader</c>.
    public const string Nader = "nader";

    /// Built-in voice <c>nira</c>.
    public const string Nira = "nira";

    /// Built-in voice <c>noeul</c>.
    public const string Noeul = "noeul";

    /// Built-in voice <c>nuri</c>.
    public const string Nuri = "nuri";

    /// Built-in voice <c>orkun</c>.
    public const string Orkun = "orkun";

    /// Built-in voice <c>pearl</c>.
    public const string Pearl = "pearl";

    /// Built-in voice <c>quartz</c>.
    public const string Quartz = "quartz";

    /// Built-in voice <c>ripple</c>.
    public const string Ripple = "ripple";

    /// Built-in voice <c>sage</c>.
    public const string Sage = "sage";

    /// Built-in voice <c>sandeul</c>.
    public const string Sandeul = "sandeul";

    /// Built-in voice <c>senda</c>.
    public const string Senda = "senda";

    /// Built-in voice <c>shida</c>.
    public const string Shida = "shida";

    /// Built-in voice <c>shimmer</c>.
    public const string Shimmer = "shimmer";

    /// Built-in voice <c>sillage</c>.
    public const string Sillage = "sillage";

    /// Built-in voice <c>stone</c>.
    public const string Stone = "stone";

    /// Built-in voice <c>tanyang</c>.
    public const string Tanyang = "tanyang";

    /// Built-in voice <c>tempo</c>.
    public const string Tempo = "tempo";

    /// Built-in voice <c>verse</c>.
    public const string Verse = "verse";

    /// Built-in voice <c>vesper</c>.
    public const string Vesper = "vesper";

    /// Built-in voice <c>willow</c>.
    public const string Willow = "willow";

    /// Built-in voice <c>yaz</c>.
    public const string Yaz = "yaz";

    /// Built-in voice <c>yomna</c>.
    public const string Yomna = "yomna";

    /// <summary>Every built-in voice name.</summary>
    public static IReadOnlyList<string> All { get; } = new[] {
        Aabha,
        Alloy,
        Ash,
        Bailin,
        Ballad,
        Beacon,
        Bossa,
        Brise,
        Calandria,
        Cedar,
        Cinder,
        Compas,
        Coral,
        Delta,
        Destello,
        Echo,
        Flitz,
        Gleam,
        Halo,
        Harema,
        Hornero,
        Juni,
        Lino,
        Luciernaga,
        Marin,
        Meridian,
        Nader,
        Nira,
        Noeul,
        Nuri,
        Orkun,
        Pearl,
        Quartz,
        Ripple,
        Sage,
        Sandeul,
        Senda,
        Shida,
        Shimmer,
        Sillage,
        Stone,
        Tanyang,
        Tempo,
        Verse,
        Vesper,
        Willow,
        Yaz,
        Yomna,
    };

    /// <summary>
    /// Voices added with GPT-Live-1.2: Mandarin (tanyang, bailin), Spanish from Spain (senda, lino),
    /// Turkish (yaz, orkun), Korean (sandeul), Indian English (aabha) and Egyptian Arabic (yomna, nader).
    /// </summary>
    public static IReadOnlyList<string> AddedInGptLive12 { get; } = new[] {
        Tanyang,
        Bailin,
        Senda,
        Lino,
        Yaz,
        Orkun,
        Sandeul,
        Aabha,
        Yomna,
        Nader,
    };
}
