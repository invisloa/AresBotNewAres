# Storage House podczas repotu

Funkcja jest domyślnie wyłączona. W profilu z włączonym Storage House wystarczy jeden przedmiot high value wykryty w ekwipunku po sprzedaży. Klasyfikacja oraz ochrona przed sprzedażą pozostają oparte na `ItemSellerService.IsItemHighValue`.

## Przebieg

1. Bot robi pełny repot przy sprzedawcy. Sprzedaje przedmioty, kupuje potiony i zamyka sklep. Wynik sprzedaży informuje, czy po sprzedaży w obsługiwanych slotach ekwipunku pozostał przedmiot high value.
2. Jeśli profil ma włączoną funkcję i wynik sprzedaży potwierdza wykrycie, bot idzie trasą `Go to storage house` i wywołuje `DropItemsToStorageHouseAsync`.
3. Po udanym depozycie bot biegnie trasą `Go out from storage house` z powrotem do punktu repot, od którego wyruszył.
4. Po potwierdzeniu powrotu bot ponownie uruchamia pełne `RepotAsync`. Otwiera sklep, uruchamia sprzedaż, kupuje brakujące potiony i zamyka sklep. Następnie koordynator wykonuje standardową weryfikację zapasów i kontynuuje flow profilu.

Przy wyłączonej funkcji lub braku wykrycia po pierwszym pełnym repocie następuje standardowa weryfikacja zapasów. Przy włączonej funkcji i wykryciu wizyta odbywa się po zamknięciu sklepu, przed końcową weryfikacją zapasów. Krok repot może wykonać najwyżej jedną wizytę w storage, także jeśli po powrocie standardowa weryfikacja wymaga ponowienia zakupów. Kolejny cykl profilu ponownie może uruchomić wizytę.

## Faza 1 — Profil, trasy i edytor

- Dodać do `BotProfile` flagę `StorageHouseEnabled` z wartością domyślną `false`. Starszy JSON, w którym brak flagi, zachowuje dotychczasowe zachowanie.
- Do kroku `Repot` dodać dwie referencje typu `BotRouteStep` z rolami `Go to storage house` oraz `Go out from storage house`. Edytor profilu udostępnia checkbox i wybór dwóch plików z `SavedPaths`. Obie referencje zachowują się przy zapisie, odczycie i odświeżaniu listy ścieżek. Po zapisaniu ścieżki pod nową nazwą można wybrać nowy plik w profilu.
- W `BotProfileLoader` sprawdzić, czy każdy krok `Repot` w profilu z włączonym storage ma obie istniejące trasy. Trasy są przypisane wyłącznie do wizyty w storage, poza rotacją `RepotPaths` oraz wyborem punktu startowego.
- Kryterium odbioru. Stary profil otwiera się z wyłączoną opcją, a nowy zachowuje flagę i obie trasy po ponownym wczytaniu. Brak pliku powoduje błąd walidacji w profilu z włączoną funkcją.

## Faza 2 — Wynik wykrywania po sprzedaży

- W `ItemSellerService` wykorzystać istniejący skan obu zakładek po sprzedaży. Zastąpić próg powyżej trzech slotów i pusty `GoToStorage` wynikiem z bieżącej sprzedaży. Do decyzji wystarczy jedno trafienie.
- Przekazać wynik przez `RepotSystem.SellItems` i `RepotSystem.RepotAsync` do koordynatora. Pominięta sprzedaż lub przerwany repot nie daje potwierdzenia wykrycia. Zaktualizować nadpisania `RepotAsync` w testach, jeśli zmieni się typ zwracany.
- Kryterium odbioru. Pojedynczy high value na dowolnej z dwóch skanowanych zakładek uruchamia warunek storage, a zwykły przedmiot i pusty ekwipunek go nie uruchamiają. Każde wywołanie repotu ma własny wynik.

## Faza 3 — Orkiestracja wizyty i powrotu

- W `BotWorkflowCoordinator.ExecuteRepotStepAsync` podjąć decyzję po pierwszym pomyślnym `RepotAsync`. Uruchomić istniejący mechanizm tras, potwierdzić dotarcie do storage, wywołać punkt integracji depozytu, przejść trasę powrotną i potwierdzić pozycję przy sprzedawcy.
- Po powrocie wywołać istniejące `RepotAsync` z pełną sprzedażą i zakupami. Decyzję o storage wykonać tylko przy pierwszym przebiegu danego kroku. Po rozpoczęciu powrotnego repotu zachować tę decyzję także przez standardowe ponowienia zakupów.
- Użyć istniejącej obsługi anulowania i śmierci. Przy nieudanej trasie, depozycie lub niepotwierdzonym powrocie zapisać etap i przyczynę w logu oraz zatrzymać przejście do następnego kroku. `DryRunRepot` pomija wizytę.
- Kryterium odbioru. Z zastępczą procedurą depozytu można zweryfikować kolejność repot, wejście, depozyt, powrót, drugi pełny repot i następny krok profilu. Wynik drugiej sprzedaży nie uruchamia ponownej wizyty.

## Faza 4 — Podpięcie depozytu i weryfikacja

- Podpiąć dostarczoną później procedurę `DropItemsToStorageHouseAsync`. Powinna przyjmować token anulowania i zwracać jawny wynik. Sukces uruchamia powrót do repotu. Do czasu podpięcia procedury profil z włączonym storage powinien zgłaszać brak gotowości przed uruchomieniem.
- Sprawdzić scenariusze z wyłączoną funkcją, bez high value i z jednym high value. Zweryfikować powrót przy pełnym zapasie potionów oraz przy brakach, ponowienie zakupu po nieudanej weryfikacji, błąd depozytu, przerwanie trasy i anulowanie. Wykonać standardowe `dotnet build` i `dotnet test`.
- Kryterium odbioru. Przedmioty high value trafiają do storage, bot wraca do właściwego sprzedawcy, uzupełnia ewentualny niedobór i kontynuuje zwykły flow profilu.
