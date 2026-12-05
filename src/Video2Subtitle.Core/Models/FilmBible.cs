namespace Video2Subtitle.Core.Models;

public sealed record Character(string Source, string Target, string? Gender = null, string? Notes = null);
public sealed record Term(string Source, string Target, string? Note = null);
public sealed record FilmBible(string Synopsis, string Tone, Character[] Characters, Term[] Terms);
