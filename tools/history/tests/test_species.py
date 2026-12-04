import unittest

import species


class SpeciesTests(unittest.TestCase):
    def test_an_id_keeps_only_letters_and_digits_in_lower_case(self):
        self.assertEqual(species.to_id("Farfetch'd-Galar"), 'farfetchdgalar')

    def test_a_mega_keys_as_its_base(self):
        for name in ('Charizard-Mega-X', 'Charizard-Mega-Y', 'Charizard-Mega', 'Charizard'):
            self.assertEqual(species.base_id(name), 'charizard')

    def test_a_drafted_mon_answers_to_its_pool_name_and_its_sprite(self):
        self.assertEqual(species.roster_keys('M-Ampharos', 'ampharos-mega'), {'mampharos', 'ampharos'})
        self.assertEqual(species.roster_keys('Pikachu', None), {'pikachu'})
        self.assertEqual(species.roster_keys('', ''), set())

    def test_a_log_species_resolves_by_its_own_id_first(self):
        roster = {'urshifurapidstrike': 'Urshifu-R', 'urshifu': 'Urshifu'}
        self.assertEqual(species.resolve(roster, 'Urshifu-Rapid-Strike'), 'Urshifu-R')

    def test_a_forme_falls_back_to_the_species_before_its_last_dash(self):
        roster = {'silvally': 'Silvally', 'charizard': 'Charizard'}
        self.assertEqual(species.resolve(roster, 'Silvally-Fire'), 'Silvally')
        self.assertEqual(species.resolve(roster, 'Charizard-Mega-X'), 'Charizard')

    def test_a_species_on_no_roster_resolves_to_nothing(self):
        self.assertIsNone(species.resolve({'pikachu': 'Pikachu'}, 'Raichu'))
        self.assertIsNone(species.resolve({'pikachu': 'Pikachu'}, 'Raichu-Alola'))

    def test_a_family_drops_every_form_and_mega_but_keeps_a_hyphenated_name(self):
        for name, family in (('Urshifu-Rapid-Strike', 'urshifu'), ('Charizard-Mega-X', 'charizard'),
                             ('Mega Slowbro', 'slowbro'), ('Mega Charizard Y', 'charizard'), ('Primal Groudon', 'groudon'), ('Chi-Yu', 'chiyu'),
                             ('Ho-Oh', 'hooh'), ('Kommo-o-Totem', 'kommoo'), ('Porygon-Z', 'porygonz'),
                             ('Yanmega', 'yanmega'), ('Meganium', 'meganium')):
            self.assertEqual(species.family_id(name), family, name)


if __name__ == '__main__':
    unittest.main()
