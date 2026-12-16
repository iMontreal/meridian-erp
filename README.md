# Meridian ERP

C# (.NET 10) ve SQLite üzerinde geliştirilen sipariş, depo stok yönetimi, üçlü satınalma eşleştirmesi ve çift taraflı muhasebe (Tek Düzen Hesap Planı) modüllü ERP çekirdeği.

İlk sürümde tek proje WinForms + JSON dosya kaydı şeklindeydi; sonradan alan kurallarını ayrı çekirdek katmanına, veritabanını ACID SQLite WAL yapısına, dış entegrasyonları ise minimal HTTP API'ye taşıdım.

## Projeler

- `src/MeridianERP.Core`: Ürün, depo, satış/satınalma siparişi, stok hareketi, yevmiye fişi modelleri ve alan doğrulama kuralları.
- `src/MeridianERP.Infrastructure`: `Microsoft.Data.Sqlite` üzerinde WAL modu, `Serializable` yazma işlemleri, iyimser eşzamanlılık (`RowVersion`) ve `Idempotency-Key` kaydı.
- `src/MeridianERP.Api`: Minimal API uçları (`/api/warehouses`, `/api/products`, `/api/stocks`, `/api/sales-orders`, `/api/purchase-orders`, `/api/ledger/accounts`, `/api/ledger/journals`).
- `src/MeridianERP.Desktop`: Çekirdeği doğrudan kullanan Windows Forms masaüstü istemcisi.
- `tests/MeridianERP.Tests`: xUnit iş kuralı, çok iş parçacıklı stok rezervasyon yarışı ve HTTP idempotency testleri.

## Neler çalışıyor?

- Stok rezervasyonu, sevk, fatura ve iptal adımlarında negatif stok veya çifte rezervasyon engeli (`RowVersion` + atomik düşüm).
- Satınalmada sipariş, mal kabul (150/153 ve 320 ara/GR-IR hesabı) ve fatura üçlü eşleştirmesi; teslim edilenden fazla faturalandırmaya izin vermez.
- Dengeli yevmiye fişi zorunluluğu (Borç = Alacak) ve ters kayıt (mahsup düzeltme).
- İsteğe bağlı `Idempotency-Key` başlığıyla tekrar eden API çağrılarında aynı yanıtı döndürme.

## Çalıştırma ve testler

```powershell
dotnet test MeridianERP.sln -c Release
```

HTTP API'yi başlatmak için:

```powershell
dotnet run --project src/MeridianERP.Api/MeridianERP.Api.csproj
```

Masaüstü istemciyi (Windows) çalıştırmak için `Start-Desktop.bat` dosyasına çift tıklayabilir veya şu komutu kullanabilirsiniz:

```powershell
dotnet run --project src/MeridianERP.Desktop/MeridianERP.Desktop.csproj
```

Veritabanı dosyası varsayılan olarak `%LOCALAPPDATA%\MeridianERP\meridian.db` altında oluşturulur ve ilk açılışta örnek Tek Düzen hesapları ile demo kayıtları yüklenir.
