"""Species ids the way the site resolves a replay's mon to a drafted pick (ReplayStatsScraper.cs)."""

MEGA_SUFFIXES = ('megax', 'megay', 'mega')


def to_id(text):
    return ''.join(c for c in text.lower() if c.isalnum())


def base_id(species):
    """The id with a mega suffix removed, so a mega and its base key the same pick."""
    species_id = to_id(species)
    for suffix in MEGA_SUFFIXES:
        if species_id.endswith(suffix):
            return species_id[:-len(suffix)]
    return species_id


def roster_keys(name, sprite):
    """Every key a drafted mon answers to: its pool name and its sprite slug."""
    keys = {base_id(name)}
    if sprite:
        keys.add(base_id(sprite))
    keys.discard('')
    return keys


def resolve(roster, species):
    """The roster entry a log species belongs to, or None. roster maps base id to entry."""
    entry = roster.get(base_id(species))
    if entry is not None:
        return entry
    dash = species.rfind('-')
    return roster.get(base_id(species[:dash])) if dash > 0 else None
