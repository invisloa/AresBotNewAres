# Powrót awaryjny po śladach na trasie EXP

**Status** — fazy 1–4 zaimplementowane. W fazie 5 zakończono symulacje i regresję .NET. Przeszły wszystkie 1724 testy. Próba w grze pozostaje do samodzielnego wykonania przez użytkownika. Pełna kompilacja rozwiązania jest zablokowana przez brak narzędzi do projektów natywnych.

## Cel i przebieg

Po serii walk postać może znaleźć się za przeszkodą. Gdy zwykły unstuck zawiedzie i bot miałby z powodu nawigacji rozpocząć repot, ma spróbować wrócić po faktycznie przebytej drodze do ostatniego zaliczonego waypointa.

1. Bot zalicza A. B jest następnym celem trasy.
2. W drodze do B bot zapisuje ślad A → atak 1 → zakręt → atak 2 → atak 3 → koniec walki.
3. Bot nie może dojść do B. Dotychczasowe próby unstuck zawodzą.
4. Tuż przed eskalacją bot zamraża ślad i przechodzi przez niego w odwrotnej kolejności aż do A. Pomija pozycje, które już osiągnął.
5. Po dotarciu do A bot wznawia zwykłą nawigację do B. Nie zalicza A ponownie, nie powtarza jego operacji ani nie przesuwa kolejki waypointów.

**Uzgodnione odstępstwo od pierwotnej propozycji** — pomijamy punkt 6. Ze względu na długi respawn mobów po powrocie do A bot od razu może atakować, zbierać loot i grupować moby zgodnie ze zwykłymi ustawieniami. Nie wprowadzamy trybu przejścia A → B bez walki.

## Zasady działania

### Rejestrowanie śladu

- Bazą jest ostatni zaliczony waypoint głównej trasy EXP. Zachowaj też rzeczywistą pozycję postaci przy zaliczeniu, bo może się różnić od współrzędnych waypointa w granicach tolerancji.
- Zbieraj pozycje od A, również przed pierwszym atakiem. Powrót wymaga co najmniej jednego rozpoczętego ataku na tym odcinku i użytecznego śladu prowadzącego do A.
- Zapisuj pozycję postaci przy rozpoczęciu ataku, także przy zmianie moba bez zwolnienia klawisza. Zachowaj informację o ataku nawet wtedy, gdy współrzędne pokrywają się z poprzednią próbką.
- Dodawaj punkty po przebyciu ustalonego dystansu, na zakrętach i po zakończeniu serii walk. Przy zmianie kierunku zachowaj wierzchołek zakrętu. Odrzucaj błędne odczyty i drgania pozycji.
- Wstrzymaj zapis podczas manewrów unstuck i powrotu. Po zakończeniu walki zachowaj historię. Przy ograniczaniu liczby próbek upraszczaj najpierw proste odcinki. Jeżeli nie da się zachować ciągłości drogi do A, uznaj ślad za nieprzydatny.
- Zaliczenie kolejnego waypointa głównej trasy rozpoczyna nowy odcinek. Zmiana mapy lub trasy, teleport, repot i zatrzymanie bota unieważniają historię i aktywny powrót.

### Decyzja o powrocie

Sprawdź możliwość powrotu w obu miejscach prowadzących do eskalacji nawigacyjnej — po wyczerpaniu limitu prób unstuck oraz po przekroczeniu czasu bez rzeczywistego postępu. Zachowaj wcześniejsze mechanizmy lokalnego unstuck i skonfigurowane próby bezpośredniego powrotu do waypointa.

Powrót działa wyłącznie na trasie EXP. Miasto, trasy repotu, jawne zatrzymanie oraz repot z innych powodów pozostają poza zakresem. Przy braku odpowiedniego śladu wykonaj dotychczasową obsługę błędu bez dodatkowego oczekiwania.

### Wykonanie powrotu i zakończenie

- Na czas powrotu wstrzymaj zwykłą nawigację, jej licznik prób i pomiar braku postępu. Nie inicjuj walk, lootu ani grupowania. Zachowaj leczenie, poty i priorytet procedur bezpieczeństwa. Poczekaj na zwolnienie sterowania przez inne operacje.
- Mierz postęp względem aktualnego punktu śladu. Po krótkim zastoju spróbuj lokalnego unstuck. Jeżeli to zawiedzie, możesz pominąć jeden punkt tylko wtedy, gdy wcześniejszy jest blisko i pominięcie nie ścina zakrętu. W razie wątpliwości zakończ próbę.
- Po sukcesie usuń wykorzystany ślad i przywróć normalną pracę. Czas powrotu nie może wywołać natychmiastowej eskalacji.
- Po porażce albo przekroczeniu limitu czasu wykonaj pierwotną eskalację dokładnie raz. Powrót nie może rekurencyjnie uruchomić kolejnego powrotu.
- Po anulowaniu zwolnij sterowanie i oddaj kontrolę procedurze, która przerwała powrót. Nie uruchamiaj dodatkowego repotu z powodu anulowania.

## Parametry startowe do weryfikacji w grze

| Parametr | Wartość |
|---|---:|
| Maksymalna liczba pozycji | 200 |
| Dystans między zwykłymi próbkami | 3 jednostki gry |
| Zmiana kierunku | 35° |
| Czas całego powrotu | 60 s |
| Czas bez postępu do punktu śladu | 5 s |
| Lokalne próby unstuck na punkt | 1 |
| Próby powrotu na odcinek między zaliczeniami waypointów | 1 |

Limit jednej próby pochodzi z tabeli parametrów pierwotnej propozycji. Dotyczy wyłącznie uruchomienia powrotu. Po sukcesie walka jest dostępna od razu. Licz próbę od faktycznego rozpoczęcia powrotu, pomijając odroczenia wynikające z zajętego sterowania.

## Plan realizacji dla agenta

Realizuj fazy kolejno. Po każdej fazie odnotuj zakres zmian i stan weryfikacji. Testy pozostałych faz uruchom na koniec prac.

### Faza 1 — model śladu i testy geometrii (wdrożona)

- [x] Wydzielono model historii jednego odcinka z identyfikatorem trasy, mapą, bazą, celem i licznikiem rozpoczętych ataków. Dodano próbkowanie, ograniczenie rozmiaru i kopię do odczytu wstecz.

**Implementacja** — [ExpBreadcrumbTrail.cs](../DriverScanTester/Services/Movement/ExpBreadcrumbTrail.cs). Każdy odcinek otrzymuje własną instancję. Pierwszą pozycją jest miejsce faktycznego zaliczenia A. Metoda `Observe` przyjmuje ruch, rozpoczęcie ataku i koniec walki. Odrzuca współrzędne NaN i nieskończone i filtruje drgania poniżej 0,1 jednostki. Kolejne ataki bez ruchu zwiększają licznik bez powielania pozycji.

`SnapshotForReturn` zwraca niezależną kopię od ostatniej obserwacji do miejsca zaliczenia A. Zwraca pustą kolekcję przy niezgodnym odcinku, braku walki, braku przemieszczenia lub utracie ciągłości. Po osiągnięciu 200 punktów model scala wyłącznie współliniowe odcinki biegnące w tę samą stronę. Jeśli to niemożliwe, odrzuca ślad, żeby zachować bezpieczeństwo na zakrętach.

**Ciągłość śladu** — `maxObservationStep` określa maksymalny dopuszczalny skok między obserwacjami, niezależny od próbkowania co 3 jednostki. Po przerwaniu ciągłości użyj `Invalidate()` i rozpocznij nową historię przy kolejnym zaliczeniu waypointa.

**Weryfikacja** — kompilacja aplikacji powiodła się. Przeszło 8/8 przypadków w [ExpBreadcrumbTrailTests.cs](../DriverScanTester.Tests/ExpBreadcrumbTrailTests.cs), a razem z `WaypointRecoveryCompatibilityTests` i `CombatGateWaypointReturnTests` przeszło 62/62. W projekcie brakuje pliku `DriverScanTester/Screenshots/Dead/2026-10-29_01-47-35.png`. Przy budowaniu testów jednorazowo pominięto kopiowanie tego obrazu przez tymczasowy plik MSBuild poza repozytorium. Konfiguracja projektu pozostała bez zmian.

**Odbiór** — testy bez klienta gry potwierdzają kolejność powrotu, zachowanie zakrętu za ścianą, obsługę powtarzających się pozycji, limit pamięci oraz odrzucenie nieciągłego śladu.

### Faza 2 — zbieranie danych podczas EXP (wdrożona)

- [x] Połączono model z zaliczaniem waypointów, odczytami ruchu oraz początkiem i końcem ataku. Zapis działa wyłącznie w trybie `ExpHuntLoopMode`. Nie zmienia decyzji o ruchu, walce ani repocie.

**Implementacja** — [MovementSystem.ExpBreadcrumbs.cs](../DriverScanTester/Services/MovementSystem.ExpBreadcrumbs.cs) rozpoczyna ślad po zaliczeniu głównego waypointa. Korzysta ze spójnych odczytów gracza i mapy z `ReadMovementPosition`. Dla całego odcinka używa źródła współrzędnych wybranego dla następnego waypointa. `CombatHandler.StartAttackEpisode` zgłasza każdy nowy atak, również bez zwolnienia klawisza. Koniec walki utrwala ostatnią zaobserwowaną pozycję.

- Podczas unstuck, cofania po problemach z maną i innych procedur powrotu zapis jest wstrzymany. Pomocnicze punkty podejścia nie zastępują bazy.
- Przeliczenie celu na tej samej trasie zachowuje bazę i historię, o ile źródło współrzędnych pozostaje zgodne. Po operacji przy waypoincie zapis czeka na kolejny zwykły punkt, ponieważ operacja mogła przemieścić postać.
- Zmiana mapy, gracza lub trasy, wejście do miasta, repot i zatrzymanie bota unieważniają ślad. Skok powyżej 25 jednostek również przerywa ciągłość. Ten próg pochodzi z istniejącego mechanizmu `ExpCombatContextTracker` i wymaga sprawdzenia przy rzeczywistej prędkości postaci w fazie 5.

**Weryfikacja** — kompilacja aplikacji powiodła się. Przeszło 9/9 przypadków w [ExpBreadcrumbIntegrationTests.cs](../DriverScanTester.Tests/ExpBreadcrumbIntegrationTests.cs). Łącznie z modelem i wybranymi testami regresji ruchu, walki, lootu i odzyskiwania trasy przeszło 307/307 testów. Podczas kompilacji testów zastosowano to samo tymczasowe pominięcie kopiowania brakującego PNG co w fazie 1. Testy korzystały z symulowanych odczytów. Próba w grze pozostaje do wykonania.

**Odbiór** — test serii trzech mobów obejmuje przełączenie celu przy trzymanym klawiszu. Ślad zachowuje dojście do pierwszego moba, pomija manewry unstuck i znika po zmianie mapy. Decyzje o ruchu i repocie pozostają bez zmian.

### Faza 3 — sterowanie powrotem (zaimplementowana, testy wykonane w fazie 5)

- [x] Przygotowano procedurę przechodzenia po zamrożonym śladzie, obsługę limitów, lokalnego unstuck, blokowania nowych aktywności, anulowania i zwalniania sterowania.

**Przebieg** — [ExpTrailReturn.cs](../DriverScanTester/Services/Movement/ExpTrailReturn.cs) śledzi postęp do kolejnych pozycji w odwrotnej kolejności. Przyjęto tolerancję dojścia 1 jednostki i minimalną poprawę dystansu 0,25 jednostki. Po 5 s bez postępu bot wykonuje jeden ruch po skosie w tył przez 200 ms, po czym ponawia podejście. Po kolejnym zastoju może pominąć pojedynczą próbkę na prostej, gdy następna leży w promieniu 3 jednostek. Nie pomija zakrętów ani bazy. Całość ma limit 60 s.

**Sterowanie** — [MovementSystem.ExpTrailReturn.cs](../DriverScanTester/Services/MovementSystem.ExpTrailReturn.cs) udostępnia `TryReturnAlongExpTrailAsync(token)`. Procedura korzysta z istniejącego mechanizmu przejmowania sterowania, ustawiania kamery i zwalniania klawiszy. Sprawdza zgodność trasy, mapy, postaci i celu, dostępność ruchu oraz stan HP. Po sukcesie resetuje pomiar postępu i licznik utknięć. B pozostaje w kolejce. Zwykła walka jest dozwolona od razu po powrocie.

**Obsługa wyniku** — pętla nawigacji czeka na wynik powrotu i decyduje o eskalacji. Odroczenie przed startem zachowuje ślad. Po rozpoczęciu powrotu ślad jest zużywany również przy przerwaniu.

| Wynik | Obsługa przez wywołującego |
|---|---|
| `Unavailable` | Brak właściwego śladu. Zachowaj pierwotną obsługę awarii. |
| `Deferred` | Odłóż decyzję bez zużywania próby, np. przy zajętej kamerze. |
| `Interrupted` | Oddaj sterowanie procedurze nadrzędnej bez dodatkowego repotu. Anulowanie tokenem propaguje wyjątek anulowania. |
| `Arrived` | Wznów zwykły EXP do B. |
| `Blocked`, `TimedOut` | Wykonaj pierwotną eskalację dokładnie raz. |

**Weryfikacja** — kompilacja aplikacji zakończona bez błędów, 178 ostrzeżeń. Nie uruchamiano testów ani klienta gry.

**Odbiór** — symulacje pozycji i czasu obejmują dojście do A, blokadę punktu, przekroczenie czasu, zajęte sterowanie, stop i zmianę mapy. Każde wyjście zwalnia przejęte sterowanie. Kolejka nadal wskazuje B.

### Faza 4 — integracja z eskalacją nawigacji (zaimplementowana, testy wykonane w fazie 5)

- [x] Podłączono wspólną decyzję o powrocie po wyczerpaniu limitu prób unstuck oraz po przekroczeniu czasu bez postępu po wcześniejszej próbie. Dodano obsługę koordynatora, wewnętrznego repotu i logi `[ExpReturn]`.

**Przebieg** — w [MovementSystem.cs](../DriverScanTester/Services/MovementSystem.cs) metody `StartReverseDiagonalRecovery` i `UpdateNavigationProgress` wywołują `TryQueueExpReturn` przed eskalacją. Metoda zamraża ślad i zapamiętuje przyczynę. W następnym cyklu, po sprawdzeniu mapy i stanu gracza, `DispatchPendingExpReturnAsync` w [MovementSystem.ExpTrailReturn.cs](../DriverScanTester/Services/MovementSystem.ExpTrailReturn.cs) sprawdza aktualność odcinka i czeka na wynik procedury z fazy 3.

- Brak użytecznego śladu pozostawia dotychczasową obsługę awarii. Powrót dotyczy głównego odcinka EXP. Pomocnicze punkty podejścia COT i cofanie po problemach z maną zachowują własne procedury.
- Odroczenie zachowuje zamrożony ślad. Obowiązkowy loot może dokończyć przekazanie sterowania. Zmiana odcinka anuluje oczekujące zgłoszenie.
- Zakończenie rozpoczętej próby zużywa ślad. Kolejna próba wymaga zaliczenia następnej bazy i nowej walki. Sukces przywraca zwykłe expienie do B. Blokada lub przekroczenie czasu przekazuje pierwotną przyczynę do `EscalateNavigationFailure`, bez ponownego zgłaszania powrotu.
- W trybie koordynatora nadal obowiązuje jego obsługa repotu. W trybie wewnętrznym podczas marszu raz na sekundę działa kontrola zapasu potów. Repot z powodu braków przerywa powrót bez dodatkowej eskalacji nawigacyjnej.

**Weryfikacja** — kompilacja aplikacji zakończona bez błędów, 178 ostrzeżeń. Zgodnie z ustaleniem nie uruchamiano testów ani klienta gry.

**Odbiór** — dla obu powodów eskalacji sukces prowadzi do normalnego EXP z aktywną walką i celem B. Porażka uruchamia dotychczasową obsługę raz. Brak walki, brak bazy, wykorzystana próba, miasto i niezależny repot nie uruchamiają powrotu.

### Faza 5 — regresja zakończona, próba w grze po stronie użytkownika

- [x] Przygotowano i uruchomiono symulacje fazy 3 oraz testy integracji fazy 4.
- [x] Skompilowano aplikację C# i wykonano pełną regresję projektu testowego .NET.
- [ ] Pełna kompilacja rozwiązania z projektami natywnymi wymaga dodatkowych narzędzi.
- [ ] Próba w grze i ewentualne dostrojenie parametrów na podstawie logów pozostają po stronie użytkownika.

**Wyniki automatyczne z 13 grudnia 2026 r.** — pełny przebieg `DriverScanTester.Tests` zakończył się wynikiem 1724/1724, bez błędów i pominięć. W tej liczbie jest 37 przypadków dotyczących śladu i powrotu, w tym 20 nowych.

- [ExpTrailReturnTests.cs](../DriverScanTester.Tests/ExpTrailReturnTests.cs) obejmuje 7 przypadków. Sprawdzono kolejność pokonywania zakrętu, pomiar postępu, warunki ominięcia próbki i limit 60 s na symulowanej osi czasu.
- [ExpTrailDispatchTests.cs](../DriverScanTester.Tests/ExpTrailDispatchTests.cs) obejmuje 13 przypadków. Symulacja z [ExpBreadcrumbIntegrationTests.cs](../DriverScanTester.Tests/ExpBreadcrumbIntegrationTests.cs) podmienia odczyty, zapis kąta kamery i zdarzenia klawiszy. Obie ścieżki eskalacji doprowadziły do A przez zakręt, umożliwiły natychmiastowy atak i zaliczenie B. Przy zablokowanym zakręcie wystąpił jeden lokalny unstuck i jedna eskalacja. Sprawdzono także odroczenie, utratę sterowania, anulowanie podczas ruchu po skosie, stop, zmianę mapy, repot z powodu potów i brak ponownej próby na tym samym odcinku.

**Warunki kompilacji** — w bieżącym drzewie brakuje pliku `DriverScanTester/Screenshots/Dead/2026-10-29_01-47-35.png`. Do testu rozpoznawania gracza pobrano oryginał z lokalnego commitu `8bbee91` i zweryfikowano identyfikator obiektu Git. Tymczasowy plik MSBuild przekazany przez `CustomAfterMicrosoftCommonTargets` podstawił obraz spoza repozytorium. Zwykłe uruchomienie testów bez tego obrazu nadal może zakończyć się błędem MSB3030.

`dotnet build DriverScanTester.sln` zwrócił MSB4278 dla projektów C++. MSBuild z Visual Studio skompilował aplikację C#, ale zwrócił MSB8020 dla `SSDrv/km` (brak `WindowsKernelModeDriver10.0`) i `SSDrv/um` (brak `v143`). Nie zmieniano konfiguracji tych projektów.

**Próba w grze** — nie została wykonana na życzenie użytkownika. Parametry pozostały bez zmian. Podczas własnej próby na trasie z zakrętem i kilkoma mobami sprawdź w logach wpisy `[ExpReturn]`.

1. Po wyczerpaniu unstuck sprawdź w `Queued` bazę, cel, liczbę ataków i próbek.
2. Po `Starting return` obserwuj, czy postać obchodzi przeszkodę po tej samej stronie i wraca do A. Po `Arrived` sprawdź możliwość natychmiastowej walki oraz kontynuację do B.
3. W razie zablokowania powrotu sprawdź, czy po `Blocked` lub `TimedOut` pojawia się tylko jedna eskalacja `[NavigationFailure]`. Zapisz czas i numer próbki do oceny progów ruchu.
