# Meridian ERP

C# (.NET 10) ile geliştirilen çok depolu stok yönetimi, satınalma üçlü eşleştirmesi (P2P), çift taraflı muhasebe (Tek Düzen Hesap Planı), JWT rol bazlı API ve GİB UBL-TR 1.2 e-Fatura XML dışa aktarma modüllü ERP uygulaması.

Veri erişim katmanı ortak `RelationalErpService` ve `ISqlDialect` üzerinden hem **SQLite** (varsayılan yerel WAL modu) hem **Microsoft SQL Server** (`Microsoft.Data.SqlClient`, `UPDLOCK`/`ROWLOCK` + `RowVersion`) ile çalışır.

![Meridian ERP Genel Bakış](docs/overview.png)

## Modüller ve projeler

- `src/MeridianERP.Core`: Ürün, depo, satış/satınalma siparişi, stok hareketi, yevmiye kuralları (`ErpInvariants`) ve faturalanmış siparişlerden UBL-TR `1.2` XML / HTML üreten `SalesOrderUblExporter`.
- `src/MeridianERP.Infrastructure`: SQLite ve SQL Server lehçeleri (`SqliteErpService`, `SqlServerErpService`), `Serializable` transaction izolasyonu, iyimser eşzamanlılık (`RowVersion`) ve `Idempotency-Key` kaydı.
- `src/MeridianERP.Api`: JWT Bearer + rol tabanlı yetkilendirme (`Admin`, `Sales`, `Warehouse`, `Accountant`), e-Fatura XML/HTML uçları (`/api/sales-orders/{orderNo}/efatura.xml`) ve `/` adresinde yerleşik web portalı.
- `src/MeridianERP.Desktop`: Tek Düzen mizanı, P2P mal kabul/fatura eşleştirmesi ve **e-Fatura XML** indirme destekli Windows Forms istemcisi.
- `tests/MeridianERP.Tests`: Hem SQLite hem gerçek SQL Server (LocalDB / container) üzerinde O2C, 3'lü P2P eşleştirmesi, 10 iş parçacıklı stok rezervasyon yarışı, JWT RBAC ve UBL-TR çıktı testleri (`9` xUnit testi).

![Satın Alma P2P](docs/purchasing.png)

![Web Portal](docs/web-portal.png)

## Çalıştırma ve testler

```powershell
dotnet test MeridianERP.sln -c Release
```

SQL Server olmadan varsayılan SQLite ile API'yi (`http://localhost:5000`) ve web portalını başlatmak için:

```powershell
dotnet run --project src/MeridianERP.Api/MeridianERP.Api.csproj
```

Microsoft SQL Server (örneğin LocalDB) ile çalıştırmak için `MERIDIAN_SQLSERVER` ortam değişkenini tanımlamanız yeterlidir:

```powershell
$env:MERIDIAN_SQLSERVER = "Server=(localdb)\MSSQLLocalDB;Initial Catalog=MeridianERP;Integrated Security=True;TrustServerCertificate=True;"
dotnet run --project src/MeridianERP.Api/MeridianERP.Api.csproj
```

Docker Compose (`meridian-api` + `mssql` 2022) ile tek komutta ayağa kaldırmak için `Dockerfile` ve `docker-compose.yml` hazırdır:

```powershell
docker compose up --build
```

Masaüstü istemciyi (Windows) çalıştırmak için [Start-Desktop.bat](Start-Desktop.bat) dosyasını veya şu komutu kullanabilirsiniz:

```powershell
dotnet run --project src/MeridianERP.Desktop/MeridianERP.Desktop.csproj
```

### API demo hesapları

API geliştirme/test kolaylığı için dört örnek kullanıcı içerir (üretim ortamında `Jwt:SigningKey` değerini güçlü bir anahtarla tanımlayıp demo hesapları kaldırın):

- `admin` / `MeridianAdmin!2026` (`Admin`, `Sales`, `Warehouse`, `Accountant`)
- `satis` / `MeridianSatis!2026` (`Sales`)
- `depo` / `MeridianDepo!2026` (`Warehouse`)
- `muhasebe` / `MeridianMuhasebe!2026` (`Accountant`)
