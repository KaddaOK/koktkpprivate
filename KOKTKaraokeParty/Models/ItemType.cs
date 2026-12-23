public enum ItemType
{
    // NOTE: values are pinned on purpose. Saved queue files (user://queue.json)
    // store ItemType as a number via Newtonsoft.Json, and value 0 was the removed
    // legacy KarafunWeb type. Keep these numbers stable so old queue files are
    // never misinterpreted (e.g. a stored Youtube=2 must not become another type).
    // A deserialized 0 (stale KarafunWeb entry) hits the unknown-type path and is
    // skipped with an error log instead of crashing or stalling the queue.

    /// <summary>
    /// Karafun via remote control API (uses song ID in Identifier field)
    /// </summary>
    KarafunRemote = 1,

    Youtube = 2,
    LocalMp3G = 3,
    LocalMp3GZip = 4,
    LocalMp4 = 5
}