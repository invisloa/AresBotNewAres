# Storage House podczas repotu

Funkcja jest domyślnie wyłączona. W profilu z włączonym Storage House wystarczy jeden zajęty slot poniżej pierwszego rzędu którejkolwiek zakładki po pełnym repocie. Ochrona cennych przedmiotów przed sprzedażą korzysta z `ItemSellerService.IsItemHighValue`.

## Przebieg

1. Bot robi pełny repot przy sprzedawcy. Sprzedaje przedmioty, kupuje potiony i zamyka sklep. Następnie sprawdza aktualny ekwipunek, w tym przedmioty kupione podczas repotu.
2. Jeśli profil ma włączoną funkcję i poniżej pierwszego rzędu którejkolwiek zakładki jest przedmiot, bot idzie trasą `Go to storage house` i wywołuje `DropItemsToStorageHouseAsync`.
3. Po udanym depozycie bot biegnie trasą `Go out from storage house` z powrotem do punktu repot, od którego wyruszył.
4. Po potwierdzeniu powrotu bot ponownie uruchamia pełne `RepotAsync`. Otwiera sklep, uruchamia sprzedaż, kupuje brakujące potiony i zamyka sklep. Następnie koordynator wykonuje standardową weryfikację zapasów i kontynuuje flow profilu.

Przy wyłączonej funkcji lub braku wykrycia po pierwszym pełnym repocie następuje standardowa weryfikacja zapasów. Przy włączonej funkcji i wykryciu wizyta odbywa się po zamknięciu sklepu, przed końcową weryfikacją zapasów. Krok repot może wykonać najwyżej jedną wizytę w storage, także jeśli po powrocie standardowa weryfikacja wymaga ponowienia zakupów. Kolejny cykl profilu ponownie może uruchomić wizytę.

## Faza 1 — Profil, trasy i edytor

- Dodać do `BotProfile` flagę `StorageHouseEnabled` z wartością domyślną `false`. Starszy JSON, w którym brak flagi, zachowuje dotychczasowe zachowanie.
- Do kroku `Repot` dodać dwie referencje typu `BotRouteStep` z rolami `Go to storage house` oraz `Go out from storage house`. Edytor profilu udostępnia checkbox i wybór dwóch plików z `SavedPaths`. Obie referencje zachowują się przy zapisie, odczycie i odświeżaniu listy ścieżek. Po zapisaniu ścieżki pod nową nazwą można wybrać nowy plik w profilu.
- W `BotProfileLoader` sprawdzić, czy każdy krok `Repot` w profilu z włączonym storage ma obie istniejące trasy. Trasy są przypisane wyłącznie do wizyty w storage, poza rotacją `RepotPaths` oraz wyborem punktu startowego.
- Kryterium odbioru. Stary profil otwiera się z wyłączoną opcją, a nowy zachowuje flagę i obie trasy po ponownym wczytaniu. Brak pliku powoduje błąd walidacji w profilu z włączoną funkcją.

## Faza 2 — Wynik skanu po repocie

- Używać tej samej listy slotów do skanu i depozytu. Do decyzji wystarczy jedno trafienie.
- Przekazać wynik z `RepotSystem.RepotAsync` do koordynatora po sprzedaży, zakupach i zamknięciu sklepu. Przerwany repot nie zwraca wyniku. Nieudany odczyt zwraca `NotScanned`.
- Kryterium odbioru. Pojedynczy przedmiot poniżej pierwszego rzędu na dowolnej zakładce uruchamia warunek storage. Pusty ekwipunek lub przedmioty wyłącznie w pierwszych rzędach pomijają wizytę. Każde wywołanie repotu ma własny wynik.

## Faza 3 — Orkiestracja wizyty i powrotu

- W `BotWorkflowCoordinator.ExecuteRepotStepAsync` podjąć decyzję po pierwszym pomyślnym `RepotAsync`. Uruchomić istniejący mechanizm tras, potwierdzić dotarcie do storage, wywołać punkt integracji depozytu, przejść trasę powrotną i potwierdzić pozycję przy sprzedawcy.
- Przed rozpoczęciem wizyty koordynator ładuje obie trasy i sprawdza ich końcowe waypointy. Koniec trasy powrotnej musi odpowiadać zapamiętanemu punktowi repot. Domyślna mapa punktu depozytu to mapa sprzedawcy. Jeśli trasa powrotna ma ustawioną mapę startową, koordynator używa jej do potwierdzenia miejsca depozytu. Po powrocie sprawdza bieżącą pozycję ponownie.
- Po powrocie wywołać istniejące `RepotAsync` z pełną sprzedażą i zakupami. Decyzję o storage wykonać tylko przy pierwszym przebiegu danego kroku. Po rozpoczęciu powrotnego repotu zachować tę decyzję także przez standardowe ponowienia zakupów.
- Użyć istniejącej obsługi anulowania i śmierci. Przy nieudanej trasie, depozycie lub niepotwierdzonym powrocie zapisać etap i przyczynę w logu oraz zatrzymać przejście do następnego kroku. `DryRunRepot` pomija wizytę.
- Kryterium odbioru. Z zastępczą procedurą depozytu można zweryfikować kolejność repot, wejście, depozyt, powrót, drugi pełny repot i następny krok profilu. Wynik drugiej sprzedaży nie uruchamia ponownej wizyty.

## Faza 4 — Podpięcie depozytu i weryfikacja

- Procedura jest przypisana w `MainViewModel` podczas tworzenia koordynatora. Skan wykrywa NPC pod kursorem, klika go prawym przyciskiem i czeka na okno rozmowy. Po potwierdzeniu rozmowy bot klika lewym przyciskiem w skalibrowany punkt `(126, 459)` względem lewego górnego rogu całego okna gry i czeka na otwarcie storage.
- `DropItemsToStorageHouse` przenosi wszystkie zajęte sloty poniżej pierwszego rzędu obu zakładek, również w Tools. Przed kliknięciem sprawdza widoczność okna storage i ekwipunku oraz ponownie odczytuje zawartość slotu. Po pierwszym przebiegu ponawia transfer tylko dla pozostałych przedmiotów w tym zakresie. Jeżeli po drugim przebiegu nadal zostały przedmioty, koordynator przechodzi w `Failed`. Sukces wymaga kompletnego odczytu ekwipunku bez przedmiotów do przekazania oraz zamknięcia storage.
- Sprawdzić scenariusze z wyłączoną funkcją, pustymi slotami poniżej pierwszego rzędu i jednym zwykłym przedmiotem w tym zakresie. Zweryfikować powrót przy pełnym zapasie potionów oraz przy brakach, ponowienie zakupu po nieudanej weryfikacji, błąd depozytu, przerwanie trasy i anulowanie. Wykonać standardowe `dotnet build` i `dotnet test`.
- Kryterium odbioru. Przedmioty poniżej pierwszego rzędu trafiają do storage, bot wraca do właściwego sprzedawcy, uzupełnia ewentualny niedobór i kontynuuje zwykły flow profilu.
