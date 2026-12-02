-- Synthetic data loaded into the disposable database after the migrations and before the test API starts.
-- It imitates the kinds of data that existed before Step 8B, without any real record:
--   photo 1     an old text-only photo (no owner, no file, no upload time), like those made by the removed POST /api/photos
--   photos 2-6  older uploads of one synthetic user, with files in the uploads folder (copied by run-tests.sh)
--               photos 2-4 have thumbnails; photos 5 and 6 are from before thumbnails existed (no thumbnail file)
--   upload history rows for photos 2-6, as the Step 8B migration backfill creates them
-- The synthetic user has no password hash, so nobody can log in as it.
-- run-tests.sh checks the cluster identity before loading this file; this check is a second line of defence.
DO $$ BEGIN
  IF current_database() <> 'photoapp_regression_test' THEN RAISE EXCEPTION 'seed.sql: refusing to run outside photoapp_regression_test'; END IF;
END $$;

INSERT INTO "AspNetUsers" ("Id","UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PasswordHash","SecurityStamp","ConcurrencyStamp",
                           "PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount","CurrentPackage")
VALUES ('00000000-0000-4000-8000-000000000001','seed.owner@example.invalid','SEED.OWNER@EXAMPLE.INVALID','seed.owner@example.invalid','SEED.OWNER@EXAMPLE.INVALID',
        false,NULL,'SEEDSECURITYSTAMP0000000000000001','00000000-0000-4000-8000-0000000000aa',false,false,true,0,'PRO');

INSERT INTO "Photos" ("Id","Description","Author") VALUES (1,'Legacy text-only photo','LegacyAuthor');

-- Sizes match the fixture files: patches.png 411 bytes, patches.jpg 919 bytes, patches.bmp 54054 bytes (all 300x60).
INSERT INTO "Photos" ("Id","Description","Author","OwnerId","UploadedAtUtc","OriginalFileName","OriginalFormat","OriginalFileSizeBytes",
                      "StoredFilePath","StoredFormat","StoredFileSizeBytes","Width","Height") VALUES
  (2,'Seed photo two','seed.owner','00000000-0000-4000-8000-000000000001',now() - interval '30 days','seed-two.png','PNG',411,'seed-2.png','PNG',411,300,60),
  (3,'Seed photo three','seed.owner','00000000-0000-4000-8000-000000000001',now() - interval '29 days','seed-three.jpg','JPG',919,'seed-3.jpg','JPG',919,300,60),
  (4,'Seed photo four','seed.owner','00000000-0000-4000-8000-000000000001',now() - interval '28 days','seed-four.bmp','BMP',54054,'seed-4.bmp','BMP',54054,300,60),
  (5,'Seed photo five','seed.owner','00000000-0000-4000-8000-000000000001',now() - interval '27 days','seed-five.png','PNG',411,'seed-5.png','PNG',411,300,60),
  (6,'Seed photo six','seed.owner','00000000-0000-4000-8000-000000000001',now() - interval '26 days','seed-six.jpg','JPG',919,'seed-6.jpg','JPG',919,300,60);

INSERT INTO "Hashtags" ("Id","Name") VALUES (1,'legacy-seed'),(2,'seed');
INSERT INTO "PhotoHashtags" ("PhotoId","HashtagId") VALUES (1,1),(2,2),(3,2),(4,2),(5,2),(6,2);

INSERT INTO "UploadHistories" ("UserId","PhotoId","UploadedAtUtc")
SELECT "OwnerId","Id","UploadedAtUtc" FROM "Photos" WHERE "Id" BETWEEN 2 AND 6;

-- Explicit ids were used above, so move the id sequences past them.
SELECT setval(pg_get_serial_sequence('"Photos"','Id'), 6);
SELECT setval(pg_get_serial_sequence('"Hashtags"','Id'), 2);
