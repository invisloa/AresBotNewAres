# Analiza statystyk przedmiotów w Legend of Ares

W pierwszym slocie sprzedaży ustaliliśmy, skąd DriverScanTester odczytuje kody Baruch i Keluhi. Hipoteza, że sąsiedni bajt daje `+8` do drugiej statystyki, pozostaje otwarta. Tooltip `Strength +15` można wyjaśnić samą sumą podstawowych bonusów Baruch i Keluhi.

## Pierwszy slot sprzedaży

- Kod `TryGetSellSlotItemStat1` odczytuje pierwszy kod statystyki jako `Byte` pod przesunięciem `+0x02` od początku rekordu. `TryGetSellSlotItemStat2` odczytuje drugi kod jako `Byte` pod `+0x04`. Podane w jednej sesji adresy Baruch i Keluhi zgadzały się z tymi przesunięciami. [Odczyt statystyk](../DriverScanTester/Services/GameMemoryService.cs#L1568)
- W [Adress1.json](../DriverScanTester/Adress1.json) zapisaliśmy osobne wpisy odczytu dla kodu drugiej statystyki i następującego po nim bajtu. Po zgłoszeniu `Dexterity +10` zmieniliśmy opis sąsiedniego bajtu na niezweryfikowany.
- Dekoder sprzedawcy sumuje bonusy siły z obu kodów. Keluhi i Dalphon mają własne zakresy kodów w drugim polu, a sąsiedni bajt nie uczestniczy w tym obliczeniu. To opis logiki sprzedawcy w DriverScanTester. Reguła wyświetlania tooltipa przez klienta pozostaje do ustalenia. [Dekoder sprzedawcy](../DriverScanTester/Services/ItemSellerService.cs#L762)

## Obserwacje z tooltipów

| Obserwacja | Co można z niej wywnioskować |
| --- | --- |
| Dalphon `+2` pokazał `+10`, a Dalphon `+10` pokazał `+18`. | Obie różnice wynoszą `8`. Zgłoszenie dało hipotezę o premii `+8`, ale brakuje jednoczesnych odczytów obu bajtów przed i po zmianie. |
| Po wpisaniu `1` zaobserwowano `Dexterity +10`. | Zmieniła się wyświetlana statystyka. Brakuje jednoznacznego zapisu, czy edytowany był kod drugiej statystyki, czy sąsiedni bajt. |
| Pierwszy slot sprzedaży pokazywał `Strength +15`. | W dekoderze sprzedawcy pasują trzy pary zdekodowanych bonusów Baruch i Keluhi — `+5` i `+10`, `+7` i `+8`, `+9` i `+6`. Dla tego egzemplarza nie zapisano kodów jednocześnie z tooltipem. |

## Pierwszy slot vendora

Zgłoszony adres ilości `0x16C437A4` miał wartość `1` (`0x01`). Dodaliśmy go do [Adress1.json](../DriverScanTester/Adress1.json) jako adres bezwzględny zależny od sesji. Z tego adresu wyliczyliśmy kandydatów na ID przedmiotu, kody obu statystyk i sąsiedni bajt. Obliczenia opierają się na przesunięciach znanych ze slotów sprzedaży lub magazynu. Układ rekordu i stały łańcuch wskaźników dla vendora pozostają niepotwierdzone.

[itemstatsanalysis.json](../DriverScanTester/itemstatsanalysis.json) zawiera importowalną listę 65 kolejnych bajtów oraz 7 opisanych wpisów dla obu układów. Windows odmówił bezpośredniego odczytu pamięci procesu, więc jedyną zapisaną wartością z tej próbki jest zgłoszona ilość. Puste pola oznaczają brak pomiaru.

## Otwarte pytania

- Dla przedmiotu ze `Strength +15` potrzebny jest wspólny zapis `Stat1`, `Stat2`, sąsiedniego bajtu i tooltipa. Pozwoli sprawdzić, czy odczytane kody wyjaśniają całą wartość.
- Znaczenie sąsiedniego bajtu wymaga porównania istniejących przedmiotów z tej samej rodziny statystyk. Najbardziej rozstrzygająca próbka zawiera ten sam kod drugiej statystyki, różne wartości sąsiedniego bajtu oraz tooltip dla każdego przedmiotu.
- Reguła premii dla Keluhi oraz jej ewentualny wpływ poza tooltipem pozostają nieustalone. Na potrzeby tej diagnozy nie wykonaliśmy zapisów do pamięci gry ani nie dodaliśmy reguły `+8` do dekodera.
