namespace ZEngine.Audio;

/// <summary>What became of a posted event (<see cref="AudioSystem.Post"/>).</summary>
public enum PostResult
{
    /// <summary>A voice started.</summary>
    Played,

    /// <summary>The mix maps the event to no sound.</summary>
    Unmapped,

    /// <summary>The mix names a sound that does not exist.</summary>
    NoSound,

    /// <summary>A one-shot too far away or too quiet to be heard.</summary>
    Inaudible,

    /// <summary>A limit of voices was reached and the louder ones stayed.</summary>
    GaveWay,

    /// <summary>The device did not take it: there is none (a silent run), or it failed.</summary>
    NoDevice,
}
