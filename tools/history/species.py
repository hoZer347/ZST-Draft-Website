"""Species ids the way the site resolves a replay's mon to a drafted pick (ReplayStatsScraper.cs)."""

MEGA_SUFFIXES = ('megax', 'megay', 'mega')
PREFIXED_FORMS = ('mega ', 'primal ')
PREFIXED_VARIANTS = (' x', ' y')
HYPHENATED = ('ho-oh', 'porygon-z', 'jangmo-o', 'hakamo-o', 'kommo-o', 'ting-lu', 'chien-pao', 'wo-chien', 'chi-yu')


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


def family_id(species):
    """The id of the species without its form, so every form and mega of a Pokemon keys the same."""
    name = species.strip().lower()
    for prefix in PREFIXED_FORMS:
        if name.startswith(prefix):
            name = name[len(prefix):]
            if name.endswith(PREFIXED_VARIANTS):
                name = name[:-len(PREFIXED_VARIANTS[0])]
    for base in HYPHENATED:
        if name == base or name.startswith(base + '-'):
            return to_id(base)
    dash = name.find('-')
    return to_id(name[:dash] if dash > 0 else name)
