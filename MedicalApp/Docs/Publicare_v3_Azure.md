# Publicare v3 pe Azure — pas cu pas (începători)

Ce face publicarea:
- **Baza de date Azure NU se înlocuiește** și nu se copiază nimic din baza locală. Pacienții, analizele, creditele și plățile din Azure rămân.
- Pe baza Azure se **adaugă** doar tabelele și coloanele noi (6 modificări: pachete de credite, recomandări, reminder, modele AI, legătura Override → pacient, Bulk email cu atașamente). Nu se șterge nimic.
- Se înlocuiește doar **programul** (imaginea Docker v2 → v3).
- Serviciul LOINC nu s-a schimbat → **nu** se republică.

Durată: ~45 min. Ordinea contează: **copie de siguranță → baza de date → imaginea nouă**.

---

## Pasul 0 — Pregătire
1. În Emergent: **Save to GitHub**.
2. Deschide **PowerShell** și rulează:
```powershell
cd C:\Projects\MedicalApp-repo
git pull
```
3. Pornește **Docker Desktop** și așteaptă să scrie *Engine running* (jos în stânga).

## Pasul 1 — Conectare la Azure + variabile
Copiază tot blocul în aceeași fereastră PowerShell (fereastra trebuie să rămână deschisă până la final):
```powershell
az login
az account set --subscription "f2e789d3-0227-4815-81c9-6dfbfca6a736"
$RG     = "rg-mymedicalapp"
$SQLSRV = "sql-mymedicalapp"
$SQLDB  = "MedicalAppDB"
$ACR    = "acrmymedicalapp"
$ACRSRV = "$ACR.azurecr.io"
$APP    = "mymedicalapp"
$V      = "v3"
```
**Verificare:** `az account show --query name -o tsv` afișează numele abonamentului.

## Pasul 2 — Copie de siguranță a bazei Azure (OBLIGATORIU)
```powershell
az sql db copy -g $RG -s $SQLSRV -n $SQLDB --dest-name "MedicalAppDB-backup-v3" -o table
az sql db show -g $RG -s $SQLSRV -n "MedicalAppDB-backup-v3" --query status -o tsv
```
Durează câteva minute. **Verificare:** a doua comandă afișează `Online`.
(În plus, Azure păstrează automat copii pe ultimele 7 zile.)

## Pasul 3 — Permite calculatorului tău accesul la baza Azure
```powershell
$MYIP = (Invoke-RestMethod https://api.ipify.org)
az sql server firewall-rule create -g $RG -s $SQLSRV -n MyPC-v3 --start-ip-address $MYIP --end-ip-address $MYIP -o table
```

## Pasul 4 — Actualizează baza de date Azure
1. În **Visual Studio**: *View → SQL Server Object Explorer* → clic dreapta pe *SQL Server* → **Add SQL Server…**
   - Server Name: `sql-mymedicalapp.database.windows.net`
   - Authentication: **SQL Server Authentication**, user și parola de admin Azure SQL
   - Database Name: `MedicalAppDB` → **Connect**
2. Clic dreapta pe **MedicalAppDB** (cel de sub `sql-mymedicalapp.database.windows.net`, **NU** cel local!) → **New Query…**
3. Numărătoare înainte (notează rezultatul):
```sql
SELECT (SELECT COUNT(*) FROM Users) AS Utilizatori, (SELECT COUNT(*) FROM PaymentTransactions) AS Plati;
```
4. Deschide fișierul `MedicalApp\Docs\Migrare_v3_PachetePlusRecomandari.sql`, selectează tot (Ctrl+A), copiază (Ctrl+C), lipește în fereastra de query (peste tot ce era) și apasă **Execute** (▶, sau Ctrl+Shift+E).
   - Mesajul trebuie să fie *Commands completed successfully*.
   - Dacă apare o eroare roșie: **oprește-te** și trimite-mi textul. Scriptul e într-o singură tranzacție → la eroare nu se aplică nimic.
5. Verificare (șterge tot din fereastră și rulează):
```sql
SELECT TOP 7 MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC;
SELECT (SELECT COUNT(*) FROM Users) AS Utilizatori, (SELECT COUNT(*) FROM PaymentTransactions) AS Plati;
```
   - Prima linie trebuie să fie `20261217233906_AddBulkEmailSelectAndAttachments`.
   - Numerele de utilizatori și plăți trebuie să fie **aceleași** ca la punctul 3.
6. **Închide Visual Studio** (altfel blochează construirea imaginii Docker).

> Scriptul se poate rula de mai multe ori fără probleme: sare peste ce există deja.

## Pasul 5 — Construiește și urcă imaginea nouă (v3)
În fereastra PowerShell de la Pasul 1:
```powershell
cd C:\Projects\MedicalApp-repo
docker compose build app
az acr login -n $ACR
docker tag mymedicalapp-app "$ACRSRV/mymedicalapp/app:$V"
docker tag mymedicalapp-app "$ACRSRV/mymedicalapp/app:latest"
docker push "$ACRSRV/mymedicalapp/app:$V"
docker push "$ACRSRV/mymedicalapp/app:latest"
```
**Verificare:** `az acr repository show-tags -n $ACR --repository mymedicalapp/app -o table` → apare `v3` (și `v2`, care rămâne pentru revenire).

## Pasul 6 — Pornește versiunea nouă
```powershell
az containerapp update -n $APP -g $RG --image "$ACRSRV/mymedicalapp/app:$V" -o none
az containerapp revision list -n $APP -g $RG --query "[].{revizie:name, activa:properties.active, stare:properties.runningState, trafic:properties.trafficWeight}" -o table
```
Așteaptă 1–2 minute. Revizia nouă trebuie să fie `Running`, cu trafic 100.
```powershell
Invoke-RestMethod https://mymedicalapp.net/healthz
az containerapp logs show -n $APP -g $RG --tail 40
```
`healthz` trebuie să răspundă `ok`; în loguri să nu fie `fail` / `Exception` repetat.

## Pasul 7 — Verificări pe site (5 minute)
Pe https://mymedicalapp.net (fereastră nouă de browser):
1. Autentificare cu contul tău → creditele și profilurile sunt ca înainte.
2. **Admin → Modele AI**: setează **gemini-3.8-flash** ca principal, apasă **Testează**, apoi **Salvează** (setările locale nu se copiază pe Azure).
3. **Admin → Pachete de credite**: verifică prețurile (pe Azure pornesc de la valorile implicite).
4. Bara de sus → **Invită și câștigă** → se deschide fereastra cu linkul tău; *Regulamentul complet* → **Înapoi**.
5. O interpretare B2C cu un buletin cunoscut (de ex. cel cu vitamina D).
6. CAM: încarcă un fișier → Edit → e-mail, pacienți, nume.
7. Stripe → *Developers → Webhooks* → endpointul live → ultimele evenimente cu `200` după o plată.

## Dacă ceva nu merge — revenire în 1 minut
```powershell
az containerapp update -n $APP -g $RG --image "$ACRSRV/mymedicalapp/app:v2" -o none
```
Baza de date rămâne cum e: modificările v3 sunt doar adăugiri, iar versiunea v2 funcționează cu ele.
Copia `MedicalAppDB-backup-v3` rămâne rezervă pentru cazul extrem.

## După o săptămână fără probleme
```powershell
az sql db delete -g $RG -s $SQLSRV -n "MedicalAppDB-backup-v3" --yes
az sql server firewall-rule delete -g $RG -s $SQLSRV -n MyPC-v3
```
(Copia costă ~5 €/lună cât timp există.)
