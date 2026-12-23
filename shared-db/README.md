# Hazır veriler

Bu klasör, projeyi ilk kez açan kişinin aynı verilerle başlaması içindir.

| Dosya | İlk açılışta kopyalandığı yer |
|---|---|
| `web/homework.db` | `web/App_Data/homework.db` |
| `web/CourseMaterials/` | `web/App_Data/CourseMaterials/` |
| `ai-service/vector_store.db` | `ai-service/data/vector_store.db` |

- Kopyalamayı uygulama kendisi yapar: web uygulaması Development ortamında, AI servisi başlarken. Elle bir şey yapmanız gerekmez.
- Yalnızca bilgisayarda henüz veritabanı yoksa kopyalanır. Var olan veritabanının üzerine hiçbir zaman yazılmaz.
- Uygulama bu klasördeki dosyaları değiştirmez. Herkesin kendi çalışması `web/App_Data` içinde kalır ve Git'e girmez.

Bu verilerle baştan başlamak için uygulamayı kapatın, `web/App_Data` klasörünün ve `ai-service/data/vector_store.db` dosyasının adını değiştirin (yedek olarak kalsınlar), sonra uygulamayı açın.

## Verileri güncelleme

1. Web uygulamasını ve AI servisini kapatın.
2. `web/App_Data/homework.db` dosyasını `shared-db/web/` içine kopyalayın. Yanında dolu bir `homework.db-wal` dosyası varsa önce uygulamayı bir kez açıp düzgün kapatın.
3. `web/App_Data` içindeki `CourseMaterials`, `SubmissionFiles` ve `AssignmentFiles` klasörlerinden var olanları da `shared-db/web/` içine kopyalayın. Veritabanı bu dosyalara başvurur.
4. `ai-service/data/vector_store.db` dosyasını `shared-db/ai-service/` içine kopyalayın.

Depoyu görebilen herkes bu verileri de görür. Gerçek kişilere ait hesap, ödev veya not eklemeyin.
