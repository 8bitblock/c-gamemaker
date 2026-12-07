string BookmarkPath(int slot)
{
    if (slot < 1 || slot > 5) throw new InvalidOperationException("Choose position slot 1 to 5.");
    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TrainerStudio", "HitmanWoA", "bookmarks", "slot-" + slot + ".json");
}
