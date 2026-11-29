using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ComicReader.Helpers;
using ComicReader.Models;
using ComicReader.Services;
using ComicReader.Services.Interfaces;
using ComicReader.Services.Native;
using ComicReader.ViewModels;
using Xunit;

namespace ComicReader.Tests
{
    public sealed class BookmarkAndChapterTests : IDisposable
    {
        private readonly string _tempRoot;

        public BookmarkAndChapterTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"ComicReaderTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        [Fact]
        public async Task Test1_Bookmark_SavePage2AndPage5_PersistsBothAndDeletingPage2LeavesPage5()
        {
            string jsonPath = Path.Combine(_tempRoot, "bookmarks.json");
            var service = new BookmarkService(jsonPath);

            bool addedPage2 = await service.SaveBookmarkAsync(new Bookmark
            {
                ComicId = "comic-1",
                ChapterId = "chap-1",
                ChapterTitle = "Chương 1",
                PageNumber = 2,
                Note = "Trang 2"
            });

            bool addedPage5 = await service.SaveBookmarkAsync(new Bookmark
            {
                ComicId = "comic-1",
                ChapterId = "chap-1",
                ChapterTitle = "Chương 1",
                PageNumber = 5,
                Note = "Trang 5"
            });

            Assert.True(addedPage2);
            Assert.True(addedPage5);

            // Verify raw JSON on disk has 2 independent records.
            string rawJsonAfterAdd = await File.ReadAllTextAsync(jsonPath);
            List<Bookmark>? diskAfterAdd = JsonSerializer.Deserialize<List<Bookmark>>(
                rawJsonAfterAdd,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(diskAfterAdd);
            Assert.Equal(2, diskAfterAdd!.Count);
            Assert.Contains(diskAfterAdd, b => b.PageNumber == 2);
            Assert.Contains(diskAfterAdd, b => b.PageNumber == 5);
            Assert.NotEqual(diskAfterAdd[0].BookmarkId, diskAfterAdd[1].BookmarkId);

            // Delete bookmark at page 2 (via RemoveBookmarkAsync) and verify 1 record remains (page 5).
            await service.RemoveBookmarkAsync("comic-1", "chap-1", 2);

            string rawJsonAfterDelete = await File.ReadAllTextAsync(jsonPath);
            List<Bookmark>? diskAfterDelete = JsonSerializer.Deserialize<List<Bookmark>>(
                rawJsonAfterDelete,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(diskAfterDelete);
            Assert.Single(diskAfterDelete!);
            Assert.Equal(5, diskAfterDelete[0].PageNumber);
        }

        [Fact]
        public async Task Test1B_Bookmark_SamePageAcrossDifferentChapters_DoesNotOverwrite()
        {
            string jsonPath = Path.Combine(_tempRoot, "bookmarks_chapters.json");
            var service = new BookmarkService(jsonPath);

            await service.SaveBookmarkAsync(new Bookmark { ComicId = "comic-1", ChapterId = "chap-1", PageNumber = 2 });
            await service.SaveBookmarkAsync(new Bookmark { ComicId = "comic-1", ChapterId = "chap-2", PageNumber = 2 });

            IReadOnlyList<Bookmark> list = await service.GetBookmarksAsync("comic-1");
            Assert.Equal(2, list.Count);
            Assert.Contains(list, b => b.ChapterId == "chap-1" && b.PageNumber == 2);
            Assert.Contains(list, b => b.ChapterId == "chap-2" && b.PageNumber == 2);

            // Calling SaveBookmarkAsync again on (chap-1, page 2) toggles/removes only chap-1 page 2.
            bool toggled = await service.SaveBookmarkAsync(new Bookmark { ComicId = "comic-1", ChapterId = "chap-1", PageNumber = 2 });
            Assert.False(toggled);

            list = await service.GetBookmarksAsync("comic-1");
            Assert.Single(list);
            Assert.Equal("chap-2", list[0].ChapterId);
        }

        [Fact]
        public void Test2_FolderParsing_TruyenA_Chuong1_50Pages_And_Chuong2_250Pages_SplitsAndWarnsUnder200()
        {
            string root = Path.Combine(_tempRoot, "LibraryRoot");
            string truyenA = Path.Combine(root, "TruyenA");
            string chuong1 = Path.Combine(truyenA, "Chuong1");
            string chuong2 = Path.Combine(truyenA, "Chuong2");

            CreateDummyImages(chuong1, 50);
            CreateDummyImages(chuong2, 250);

            FolderParseResult parsed = FolderChapterParser.ParseFolder(root);

            Assert.Single(parsed.SeriesGroups);
            FolderSeriesGroup series = parsed.SeriesGroups[0];
            Assert.Equal("TruyenA", series.DisplayName);

            // Chuong1 (50) + Chuong2.1 (199) + Chuong2.2 (51) = 3 chapters, every chapter strictly < 200 pages.
            Assert.Equal(3, series.Chapters.Count);
            Assert.Equal(50, series.Chapters[0].PageCount);
            Assert.Equal(199, series.Chapters[1].PageCount);
            Assert.Equal(51, series.Chapters[2].PageCount);
            Assert.All(series.Chapters, ch => Assert.True(ch.PageCount < 200, $"Chapter {ch.Title} exceeded 199 pages: {ch.PageCount}"));

            // Verify warning emitted and ComicFolder populated.
            Assert.Single(parsed.Warnings);
            Assert.Contains("Chuong2", parsed.Warnings[0]);
            Assert.Equal(3, parsed.Folder.Chapters.Count);
            Assert.Equal(50, parsed.Folder.Chapters[0].ImagePaths.Count);
            Assert.Equal(199, parsed.Folder.Chapters[1].ImagePaths.Count);
            Assert.Equal(51, parsed.Folder.Chapters[2].ImagePaths.Count);
        }

        [Fact]
        public void Test3_FolderParsing_MultiLevelNestedSeries_NeverFlattensDifferentStoriesOrChapters()
        {
            string root = Path.Combine(_tempRoot, "MultiSeries");
            CreateDummyImages(Path.Combine(root, "TruyenA", "Vol1", "Chap1"), 12);
            CreateDummyImages(Path.Combine(root, "TruyenA", "Vol1", "Chap2"), 18);
            CreateDummyImages(Path.Combine(root, "TruyenB", "Chap1"), 25);

            FolderParseResult parsed = FolderChapterParser.ParseFolder(root);

            Assert.Equal(2, parsed.SeriesGroups.Count);
            Assert.Equal("TruyenA", parsed.SeriesGroups[0].DisplayName);
            Assert.Equal(2, parsed.SeriesGroups[0].Chapters.Count);
            Assert.Equal(12, parsed.SeriesGroups[0].Chapters[0].PageCount);
            Assert.Equal(18, parsed.SeriesGroups[0].Chapters[1].PageCount);

            Assert.Equal("TruyenB", parsed.SeriesGroups[1].DisplayName);
            Assert.Single(parsed.SeriesGroups[1].Chapters);
            Assert.Equal(25, parsed.SeriesGroups[1].Chapters[0].PageCount);
        }

        [Fact]
        public async Task Test4_ZipParsing_SplitsInternalFoldersAndOversizedChaptersUnder200Pages()
        {
            string zipPath = Path.Combine(_tempRoot, "multi_chapter.zip");
            using (FileStream fs = File.Create(zipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                for (int i = 1; i <= 30; i++)
                {
                    ZipArchiveEntry entry = archive.CreateEntry($"Manga/Chuong1/{i:D3}.jpg");
                    using Stream s = entry.Open();
                    s.WriteByte(0xFF);
                }

                for (int i = 1; i <= 250; i++)
                {
                    ZipArchiveEntry entry = archive.CreateEntry($"Manga/Chuong2/{i:D3}.jpg");
                    using Stream s = entry.Open();
                    s.WriteByte(0xFF);
                }
            }

            var warnings = new List<string>();
            List<ChapterModel> chapters = ZipService.DiscoverChapters(zipPath, ComicFormat.Zip, warnings);

            Assert.Equal(3, chapters.Count);
            Assert.Equal(30, chapters[0].PageCount);
            Assert.Equal(199, chapters[1].PageCount);
            Assert.Equal(51, chapters[2].PageCount);
            Assert.All(chapters, ch => Assert.True(ch.PageCount < 200));
            Assert.Single(warnings);

            // Opening chapter 1 session only loads 30 pages, not 280.
            var zipService = new ZipService();
            using IComicReadSession session = await zipService.OpenChapterSessionAsync(zipPath, chapters[0]);
            Assert.Equal(30, session.PageCount);
        }

        [Fact]
        public async Task Test5_PdfParsing_Splits250PagePdfIntoChaptersUnder200Pages()
        {
            string pdfPath = Path.Combine(_tempRoot, "long_comic.pdf");
            WriteMinimalPdf(pdfPath, pageCount: 250);

            var warnings = new List<string>();
            List<ChapterModel> chapters = PdfService.DiscoverChapters(pdfPath, warnings);

            Assert.Equal(2, chapters.Count);
            Assert.Equal(0, chapters[0].StartPageIndex);
            Assert.Equal(199, chapters[0].PageCount);
            Assert.Equal(199, chapters[1].StartPageIndex);
            Assert.Equal(51, chapters[1].PageCount);
            Assert.All(chapters, ch => Assert.True(ch.PageCount < 200));
            Assert.Single(warnings);

            var pdfService = new PdfService();
            using IComicReadSession chap2Session = await pdfService.OpenChapterSessionAsync(pdfPath, chapters[1]);
            Assert.Equal(51, chap2Session.PageCount);
        }

        [Fact]
        public async Task Test6_ReaderViewModel_ChaptersBookmarkAndJumpAcrossChapters()
        {
            string root = Path.Combine(_tempRoot, "ReaderComic");
            CreateDummyImages(Path.Combine(root, "Chap1"), 10);
            CreateDummyImages(Path.Combine(root, "Chap2"), 12);

            string bmPath = Path.Combine(_tempRoot, "vm_bookmarks.json");
            var bookmarkService = new BookmarkService(bmPath);
            var storage = new InMemoryStorageService();
            var factory = new ComicReaderFactory(new PdfService(), new ZipService(), new FolderImageReaderService());
            var vm = new ReaderViewModel(factory, storage, bookmarkService);

            var comic = new ComicBook
            {
                Id = "vm-comic-1",
                DisplayName = "ReaderComic",
                FilePath = root,
                Format = ComicFormat.Folder
            };

            await vm.LoadComicAsync(comic);
            Assert.Equal(2, vm.Chapters.Count);
            Assert.True(vm.HasMultipleChapters);
            Assert.True(vm.HasNextChapter);

            // Bookmark page 2 and page 5 in Chap1
            vm.JumpToPage(2);
            await vm.AddBookmarkCommand.ExecuteAsync(null);
            vm.JumpToPage(5);
            await vm.AddBookmarkCommand.ExecuteAsync(null);

            Assert.Equal(2, vm.Bookmarks.Count);
            Assert.Equal(2, vm.CurrentChapterBookmarks.Count);

            // Switch to NextChapter -> resets page back to 1
            await vm.NextChapterCommand.ExecuteAsync(null);
            Assert.Equal(vm.Chapters[1].ChapterId, vm.CurrentChapterId);
            Assert.Equal(1, vm.CurrentPage);
            Assert.Equal(12, vm.TotalPages);

            // Bookmark page 4 in Chap2 -> total 3 bookmarks across 2 chapters
            vm.JumpToPage(4);
            await vm.AddBookmarkCommand.ExecuteAsync(null);
            Assert.Equal(3, vm.Bookmarks.Count);
            Assert.Single(vm.CurrentChapterBookmarks);

            // Click Chap1 page 2 bookmark -> jumps back to Chap1 and Page 2
            Bookmark chap1Page2 = vm.Bookmarks.First(b => b.ChapterId == vm.Chapters[0].ChapterId && b.PageNumber == 2);
            await vm.NavigateToBookmarkCommand.ExecuteAsync(chap1Page2);
            Assert.Equal(vm.Chapters[0].ChapterId, vm.CurrentChapterId);
            Assert.Equal(2, vm.CurrentPage);

            vm.Cleanup();
        }

        [Fact]
        public async Task Test7_ImportComicAndFolder_ImportsNewSeriesEvenWhenCoverFailsAndSurfacesExisting()
        {
            string folderRoot = Path.Combine(_tempRoot, "NewMangaFolder");
            CreateDummyImages(Path.Combine(folderRoot, "BoTruyenMoi", "Chuong1"), 5);

            string zipPath = Path.Combine(_tempRoot, "standalone_new.zip");
            using (FileStream fs = File.Create(zipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("001.jpg");
                using Stream s = entry.Open();
                s.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            }

            var storage = new InMemoryStorageService();
            var factory = new ComicReaderFactory(new PdfService(), new ZipService(), new FolderImageReaderService());
            var fileService = new StubFileService(new[] { zipPath }, folderRoot);
            var folderVm = new FolderViewModel(fileService, storage, factory);
            var mainVm = new MainViewModel(fileService, storage, factory, new BookmarkService(Path.Combine(_tempRoot, "bm7.json")), folderVm);

            await mainVm.InitializeAsync();

            // 1. Import standalone ZIP (note dummy JPEG bytes fail Avalonia decode -> cover fallback null, must still import!)
            await mainVm.ImportComicCommand.ExecuteAsync(null);
            Assert.Single(mainVm.FilteredComics);
            Assert.Equal("standalone_new", mainVm.FilteredComics[0].DisplayName);

            // 2. Import multi-level Folder -> creates Folder + ComicBook inside it
            await folderVm.ImportFolderCommand.ExecuteAsync(null);
            Assert.Single(folderVm.CombinedItems);
            Assert.Single(folderVm.FolderComics);
            Assert.Equal("BoTruyenMoi", folderVm.FolderComics[0].DisplayName);
        }

        [Fact]
        public void Test8_Layer3_IComicEngine_SafeHandleOpensChapterScopedZipAndFallsBackGracefully()
        {
            string zipPath = Path.Combine(_tempRoot, "engine_chapters.zip");
            using (FileStream fs = File.Create(zipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                for (int i = 1; i <= 5; i++)
                {
                    ZipArchiveEntry e1 = archive.CreateEntry($"Ch1/{i:D2}.jpg");
                    using Stream s1 = e1.Open();
                    s1.Write(new byte[] { 0xFF, 0xD8, (byte)i, 0xD9 });
                }
                for (int i = 1; i <= 3; i++)
                {
                    ZipArchiveEntry e2 = archive.CreateEntry($"Ch2/{i:D2}.jpg");
                    using Stream s2 = e2.Open();
                    s2.Write(new byte[] { 0xFF, 0xD8, (byte)(i + 10), 0xD9 });
                }
            }

            List<ChapterModel> chapters = ZipService.DiscoverChapters(zipPath, ComicFormat.Zip);
            Assert.Equal(2, chapters.Count);

            IComicEngine engine = new RustComicEngine();
            if (engine.IsAvailable)
            {
                using SafeDocumentHandle? handle = engine.OpenZipDocument(zipPath, chapters[1].ZipEntryNames);
                Assert.NotNull(handle);
                Assert.Equal(3, engine.GetPageCount(handle!));
                byte[]? raw = engine.GetPageRawBytes(handle!, 0);
                Assert.NotNull(raw);
                Assert.Equal(11, raw![2]);
            }
        }

        [Fact]
        public async Task Test9_ReaderViewModel_BookmarksSortedDescending_SingleComicShowsPageOnly_AndToggleToolbars()
        {
            // 1. Multi-chapter comic: verify descending order (Chapter desc -> Page desc) and DisplayLabel
            string multiRoot = Path.Combine(_tempRoot, "MultiSorted");
            CreateDummyImages(Path.Combine(multiRoot, "Chuong 1"), 10);
            CreateDummyImages(Path.Combine(multiRoot, "Chuong 2"), 15);
            CreateDummyImages(Path.Combine(multiRoot, "Chuong 10"), 20);

            var bmService = new BookmarkService(Path.Combine(_tempRoot, "bm_sorted.json"));
            var storage = new InMemoryStorageService();
            var factory = new ComicReaderFactory(new PdfService(), new ZipService(), new FolderImageReaderService());
            var vm = new ReaderViewModel(factory, storage, bmService);

            var multiComic = new ComicBook
            {
                Id = "multi-sorted-1",
                DisplayName = "MultiSorted",
                FilePath = multiRoot,
                Format = ComicFormat.Folder
            };

            await vm.LoadComicAsync(multiComic);
            Assert.Equal(3, vm.Chapters.Count);
            Assert.True(vm.AreToolbarsVisible);

            // Toggle toolbars off -> hides bookmark panel too; toggle again -> shows toolbars
            vm.IsBookmarkPanelOpen = true;
            vm.ToggleToolbarsCommand.Execute(null);
            Assert.False(vm.AreToolbarsVisible);
            Assert.False(vm.IsBookmarkPanelOpen);
            vm.ToggleToolbarsCommand.Execute(null);
            Assert.True(vm.AreToolbarsVisible);

            // Add bookmarks out of order: Chap 1 p3, Chap 10 p5 & p18, Chap 2 p4 & p12
            vm.JumpToPage(3);
            await vm.AddBookmarkCommand.ExecuteAsync(null); // Chuong 1, p3

            await vm.NextChapterCommand.ExecuteAsync(null); // Chuong 2
            await vm.NextChapterCommand.ExecuteAsync(null); // Chuong 10
            vm.JumpToPage(5);
            await vm.AddBookmarkCommand.ExecuteAsync(null); // Chuong 10, p5
            vm.JumpToPage(18);
            await vm.AddBookmarkCommand.ExecuteAsync(null); // Chuong 10, p18

            await vm.PreviousChapterCommand.ExecuteAsync(null); // Chuong 2
            vm.JumpToPage(4);
            await vm.AddBookmarkCommand.ExecuteAsync(null); // Chuong 2, p4
            vm.JumpToPage(12);
            await vm.AddBookmarkCommand.ExecuteAsync(null); // Chuong 2, p12

            Assert.Equal(5, vm.Bookmarks.Count);
            Assert.Equal(new[]
            {
                "Chương 10 • Trang 18",
                "Chương 10 • Trang 5",
                "Chương 2 • Trang 12",
                "Chương 2 • Trang 4",
                "Chương 1 • Trang 3"
            }, vm.Bookmarks.Select(b => b.DisplayLabel).ToArray());

            vm.Cleanup();

            // 1B. Multi-chapter ZIP with verbose folder names (e.g. NetTruyen): verify ShortTitle, Bookmark DisplayLabel, and sorting
            string zipVerbosePath = Path.Combine(_tempRoot, "VoLuyenDinhPhong.zip");
            using (FileStream fs = File.Create(zipVerbosePath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                for (int i = 1; i <= 5; i++)
                {
                    ZipArchiveEntry e1 = archive.CreateEntry($"Vo Luyen/Võ Luyện Đỉnh Phong Chap 1 Next Chap 2 - NetTruyen/{i:D2}.jpg");
                    using Stream s1 = e1.Open();
                    s1.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                }
                for (int i = 1; i <= 8; i++)
                {
                    ZipArchiveEntry e10 = archive.CreateEntry($"Vo Luyen/Võ Luyện Đỉnh Phong Chap 10 Next Chap 11 - NetTruyen/{i:D2}.jpg");
                    using Stream s10 = e10.Open();
                    s10.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
                }
            }

            var zipComic = new ComicBook
            {
                Id = "zip-verbose-1",
                DisplayName = "VoLuyenDinhPhong",
                FilePath = zipVerbosePath,
                Format = ComicFormat.Zip
            };

            var vmZip = new ReaderViewModel(factory, storage, bmService);
            await vmZip.LoadComicAsync(zipComic);
            Assert.Equal(new[] { "Chương 1", "Chương 10" }, vmZip.Chapters.Select(c => c.ShortTitle).ToArray());

            vmZip.JumpToPage(2);
            await vmZip.AddBookmarkCommand.ExecuteAsync(null);
            await vmZip.NextChapterCommand.ExecuteAsync(null); // Chap 10
            vmZip.JumpToPage(6);
            await vmZip.AddBookmarkCommand.ExecuteAsync(null);

            Assert.Equal(new[] { "Chương 10 • Trang 6", "Chương 1 • Trang 2" },
                vmZip.Bookmarks.Select(b => b.DisplayLabel).ToArray());

            vmZip.Cleanup();

            // 2. Single comic ("bộ lẻ"): verify DisplayLabel shows ONLY "Trang X" and sorted descending by page
            string singleRoot = Path.Combine(_tempRoot, "SingleComic");
            CreateDummyImages(singleRoot, 30);
            var singleComic = new ComicBook
            {
                Id = "single-1",
                DisplayName = "BoLeTest",
                FilePath = singleRoot,
                Format = ComicFormat.Folder
            };

            var vmSingle = new ReaderViewModel(factory, storage, bmService);
            await vmSingle.LoadComicAsync(singleComic);
            Assert.False(vmSingle.HasMultipleChapters);

            vmSingle.JumpToPage(2);
            await vmSingle.AddBookmarkCommand.ExecuteAsync(null);
            vmSingle.JumpToPage(25);
            await vmSingle.AddBookmarkCommand.ExecuteAsync(null);
            vmSingle.JumpToPage(9);
            await vmSingle.AddBookmarkCommand.ExecuteAsync(null);

            Assert.Equal(new[] { "Trang 25", "Trang 9", "Trang 2" },
                vmSingle.Bookmarks.Select(b => b.DisplayLabel).ToArray());

            vmSingle.Cleanup();
        }

        [Fact]
        public void Test10_FileService_DetectsExtensionlessZipAndPdfByMagicBytes()
        {
            var fileService = new FileService();

            // Extensionless ZIP file (as returned by some Android SAF providers)
            string noExtZip = Path.Combine(_tempRoot, "OnePiece_Vol1_NoExt");
            using (FileStream fs = File.Create(noExtZip))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("001.jpg");
                using Stream s = entry.Open();
                s.WriteByte(0xFF);
            }

            Assert.Equal(ComicFormat.Zip, fileService.DetectFormat(noExtZip));

            // Extensionless PDF file
            string noExtPdf = Path.Combine(_tempRoot, "SoloLeveling_Vol1_NoExt");
            WriteMinimalPdf(noExtPdf, pageCount: 3);

            Assert.Equal(ComicFormat.Pdf, fileService.DetectFormat(noExtPdf));

            // Unknown binary file should still return Unknown
            string unknownBin = Path.Combine(_tempRoot, "RandomFile_NoExt");
            File.WriteAllBytes(unknownBin, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 });
            Assert.Equal(ComicFormat.Unknown, fileService.DetectFormat(unknownBin));
        }

        [Fact]
        public void Test11_UpdateService_StrictlyFiltersOfficialReleasesAndIgnoresBetaOrDraft()
        {
            const string mockReleasesJson = """
            [
              {
                "tag_name": "v2.0.0",
                "draft": true,
                "prerelease": false,
                "name": "Draft Release",
                "body": "Should be ignored because draft is true",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v2.0.0.apk", "size": 65000000 }
                ]
              },
              {
                "tag_name": "v1.9.0",
                "draft": false,
                "prerelease": true,
                "name": "Prerelease",
                "body": "Should be ignored because prerelease is true",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v1.9.0.apk", "size": 65000000 }
                ]
              },
              {
                "tag_name": "v1.5.0-beta",
                "draft": false,
                "prerelease": false,
                "name": "Beta Tag",
                "body": "Should be ignored because tag has -beta suffix",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v1.5.0-beta.apk", "size": 64000000 }
                ]
              },
              {
                "tag_name": "test-build-99",
                "draft": false,
                "prerelease": false,
                "name": "Test Tag",
                "body": "Should be ignored because not ^vX.Y.Z$",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/test.apk", "size": 64000000 }
                ]
              },
              {
                "tag_name": "v1.3.0",
                "draft": false,
                "prerelease": false,
                "name": "No APK attached",
                "body": "Should be ignored because assets contain no apk",
                "assets": [
                  { "name": "ComicReader-win-x64.zip", "browser_download_url": "https://example.com/win.zip", "size": 50000000 }
                ]
              },
              {
                "tag_name": "v1.2.0",
                "draft": false,
                "prerelease": false,
                "name": "ComicReader v1.2.0",
                "body": "Fix pinch zoom & update APK",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/com.ComicReader.DQ-Signed.apk", "size": 64500000 }
                ]
              },
              {
                "tag_name": "v1.1.0",
                "draft": false,
                "prerelease": false,
                "name": "Older Official",
                "body": "Older release",
                "assets": [
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v1.1.0.apk", "size": 63000000 }
                ]
              }
            ]
            """;

            AppReleaseInfo? latest = UpdateService.ParseLatestOfficialRelease(mockReleasesJson, forAndroid: true);

            Assert.NotNull(latest);
            Assert.Equal("v1.2.0", latest.VersionTag);
            Assert.Equal(new Version(1, 2, 0), latest.Version);
            Assert.Equal("https://example.com/com.ComicReader.DQ-Signed.apk", latest.ApkDownloadUrl);
            Assert.Equal(64500000, latest.ApkSizeBytes);
            Assert.Equal("Fix pinch zoom & update APK", latest.Changelog);

            // Version comparison checks
            Assert.True(latest.Version > UpdateService.ParseVersionString("1.0.0"));
            Assert.False(latest.Version > UpdateService.ParseVersionString("1.2.0"));
        }

        [Fact]
        public void Test12_UpdateService_ExtractAndroidChangelog_HandlesAllMixedFormatsAndScenarios()
        {
            // 1. Desktop first -> android: without markdown '#' -> shared section -> divider + footer
            const string mixedNotes = """
            Desktop:
            - Fix phím tắt F11
            - Tối ưu standalone exe

            android:
            - Fix zoom 2 ngón siêu mượt
            - Đổi giao diện giống desktop nhưng tối ưu cảm ứng

            Tính năng cho cả 2 phiên bản:
            - Lọc tên chương tự động
            ---
            Cảm ơn các bạn đã ủng hộ!
            """;

            string extracted1 = UpdateService.ExtractAndroidChangelog(mixedNotes);
            Assert.DoesNotContain("Fix phím tắt F11", extracted1);
            Assert.DoesNotContain("standalone exe", extracted1);
            Assert.Contains("android:", extracted1);
            Assert.Contains("Fix zoom 2 ngón siêu mượt", extracted1);
            Assert.Contains("Đổi giao diện giống desktop", extracted1); // scenario 15 protected!
            Assert.Contains("Lọc tên chương tự động", extracted1);
            Assert.Contains("Cảm ơn các bạn đã ủng hộ!", extracted1);

            // 2. Inline mixed list (brackets, colons, trailing parens, natural Vietnamese, nested bullets, numbered)
            const string inlineMixed = """
            - [Desktop] Sửa chuột giữa
            - Windows: Fix thanh tiêu đề
            - Trên PC thêm cuộn trang nhanh
            - Cải thiện lưu cache (EXE)
            - [Android] Sửa zoom lệch tâm
            - Trên điện thoại thêm nút Update
            - Sửa lỗi đọc truyện chung
            - Bản Desktop:
              - Fix lỗi con 1
              - Fix lỗi con 2
            - Bản Android:
              - Fix con Android 1
            1. PC - Cải thiện hiệu năng
            2. Mobile: Nâng cấp tải ngầm
            """;

            string extracted2 = UpdateService.ExtractAndroidChangelog(inlineMixed);
            Assert.DoesNotContain("Sửa chuột giữa", extracted2);
            Assert.DoesNotContain("Fix thanh tiêu đề", extracted2);
            Assert.DoesNotContain("Trên PC thêm", extracted2);
            Assert.DoesNotContain("(EXE)", extracted2);
            Assert.DoesNotContain("Fix lỗi con 1", extracted2);
            Assert.DoesNotContain("1. PC - Cải thiện", extracted2);

            Assert.Contains("Sửa zoom lệch tâm", extracted2);
            Assert.Contains("Trên điện thoại thêm nút Update", extracted2);
            Assert.Contains("Sửa lỗi đọc truyện chung", extracted2);
            Assert.Contains("Fix con Android 1", extracted2);
            Assert.Contains("2. Mobile: Nâng cấp tải ngầm", extracted2);

            // 3. Shared/Android-only release without Desktop keywords stays 100% untouched
            const string androidOnly = """
            - Tăng tốc độ đọc ZIP
            - Sửa lỗi thư mục đa tầng
            """;
            Assert.Equal(androidOnly.Trim(), UpdateService.ExtractAndroidChangelog(androidOnly));
        }

        [Fact]
        public void Test13_UpdateService_DesktopReleaseAndBidirectionalEnglishChangelog()
        {
            // 1. Flexible versions (v2.0, v10.1.3), rejects prerelease/beta, selects .exe for Desktop
            const string releasesJson = """
            [
              {
                "tag_name": "v10.2.0-beta",
                "draft": false,
                "prerelease": true,
                "name": "Beta Build",
                "body": "- Experimental",
                "assets": [
                  { "name": "ComicReader.exe", "browser_download_url": "https://example.com/beta.exe", "size": 50000000 }
                ]
              },
              {
                "tag_name": "v2.0",
                "draft": false,
                "prerelease": false,
                "name": "Major 2.0",
                "body": "Major update",
                "assets": [
                  { "name": "ComicReader-win-x64.zip", "browser_download_url": "https://example.com/win.zip", "size": 55000000 },
                  { "name": "ComicReader-macos.zip", "browser_download_url": "https://example.com/mac.zip", "size": 55000000 },
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v2.apk", "size": 65000000 }
                ]
              },
              {
                "tag_name": "v10.1.3",
                "draft": false,
                "prerelease": false,
                "name": "Desktop & Android v10.1.3",
                "body": "## Android\n- Fixed 1440px bitmap decode\n- On mobile, improved touch pinch\n## Desktop\n- Added F11 fullscreen shortcut\n- On Windows, fixed high-DPI scaling",
                "assets": [
                  { "name": "ComicReader-linux.zip", "browser_download_url": "https://example.com/linux.zip", "size": 50000000 },
                  { "name": "ComicReader.exe", "browser_download_url": "https://example.com/ComicReader.exe", "size": 72000000 },
                  { "name": "com.ComicReader.DQ-Signed.apk", "browser_download_url": "https://example.com/v10.1.3.apk", "size": 66000000 }
                ]
              }
            ]
            """;

            AppReleaseInfo? desktopRelease = UpdateService.ParseLatestOfficialRelease(releasesJson, forAndroid: false);
            Assert.NotNull(desktopRelease);
            Assert.Equal("v10.1.3", desktopRelease.VersionTag);
            Assert.Equal(new Version(10, 1, 3), desktopRelease.Version);
            Assert.Equal("ComicReader.exe", desktopRelease.ApkFileName);
            Assert.Equal("https://example.com/ComicReader.exe", desktopRelease.ApkDownloadUrl);
            Assert.Contains("Added F11 fullscreen shortcut", desktopRelease.Changelog);
            Assert.Contains("On Windows, fixed high-DPI scaling", desktopRelease.Changelog);
            Assert.DoesNotContain("Fixed 1440px bitmap decode", desktopRelease.Changelog);
            Assert.DoesNotContain("On mobile, improved touch pinch", desktopRelease.Changelog);

            // Also verify Windows .zip fallback works for v2.0 when filtering only v2.0
            const string zipOnlyRelease = """
            [
              {
                "tag_name": "v2.0",
                "draft": false,
                "prerelease": false,
                "name": "Zip Release",
                "body": "Common fix",
                "assets": [
                  { "name": "ComicReader-macos.zip", "browser_download_url": "https://example.com/mac.zip", "size": 50000000 },
                  { "name": "ComicReader-win-x64.zip", "browser_download_url": "https://example.com/win.zip", "size": 55000000 }
                ]
              }
            ]
            """;
            AppReleaseInfo? zipFallback = UpdateService.ParseLatestOfficialRelease(zipOnlyRelease, forAndroid: false);
            Assert.NotNull(zipFallback);
            Assert.Equal(new Version(2, 0, 0), zipFallback.Version);
            Assert.Equal("ComicReader-win-x64.zip", zipFallback.ApkFileName);

            // 2. Bidirectional English changelog filtering across Desktop & Android
            const string mixedEnglishNotes = """
            ### Windows & Desktop
            - On desktop, added dual-page spread mode
            - For Windows, improved titlebar snap behavior
            - Windows build now supports auto-update .exe
            - Fixed window restore bounds (PC)
            - Desktop:
              - Added Ctrl+Tab navigation
              - Fixed right-click menu flicker

            ### Android
            - On android, capped page decode to 1440px
            - For mobile, reduced thermal throttling during rapid swipe
            - APK build targets Android 15 cleanly
            - Android:
              - Improved 2-finger pinch zoom center
              - Desktop-inspired sidebar cards tuned for touch

            ## Cross-platform
            - [Both] Faster CBZ/PDF indexing
            - Fixed crash when opening corrupted ZIP archives
            ---
            ```txt
            Android=false Desktop=true
            ```
            Thanks for using ComicReader!
            """;

            string desktopLog = UpdateService.ExtractDesktopChangelog(mixedEnglishNotes);
            Assert.Contains("On desktop, added dual-page spread mode", desktopLog);
            Assert.Contains("For Windows, improved titlebar snap behavior", desktopLog);
            Assert.Contains("Windows build now supports auto-update .exe", desktopLog);
            Assert.Contains("Fixed window restore bounds (PC)", desktopLog);
            Assert.Contains("Added Ctrl+Tab navigation", desktopLog);
            Assert.Contains("Faster CBZ/PDF indexing", desktopLog);
            Assert.Contains("Fixed crash when opening corrupted ZIP archives", desktopLog);
            Assert.Contains("Thanks for using ComicReader!", desktopLog);
            Assert.DoesNotContain("capped page decode to 1440px", desktopLog);
            Assert.DoesNotContain("reduced thermal throttling", desktopLog);
            Assert.DoesNotContain("APK build targets Android 15", desktopLog);
            Assert.DoesNotContain("Improved 2-finger pinch zoom center", desktopLog);
            Assert.DoesNotContain("Desktop-inspired sidebar cards", desktopLog);

            string androidLog = UpdateService.ExtractAndroidChangelog(mixedEnglishNotes);
            Assert.Contains("On android, capped page decode to 1440px", androidLog);
            Assert.Contains("For mobile, reduced thermal throttling", androidLog);
            Assert.Contains("APK build targets Android 15 cleanly", androidLog);
            Assert.Contains("Improved 2-finger pinch zoom center", androidLog);
            Assert.Contains("Desktop-inspired sidebar cards tuned for touch", androidLog);
            Assert.Contains("Faster CBZ/PDF indexing", androidLog);
            Assert.Contains("Thanks for using ComicReader!", androidLog);
            Assert.DoesNotContain("added dual-page spread mode", androidLog);
            Assert.DoesNotContain("improved titlebar snap behavior", androidLog);
            Assert.DoesNotContain("Added Ctrl+Tab navigation", androidLog);
        }

        private static void CreateDummyImages(string folderPath, int count)
        {
            Directory.CreateDirectory(folderPath);
            for (int i = 1; i <= count; i++)
            {
                File.WriteAllBytes(Path.Combine(folderPath, $"{i:D3}.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            }
        }

        private static void WriteMinimalPdf(string outputPath, int pageCount)
        {
            var sb = new StringBuilder();
            var offsets = new List<long>();

            sb.Append("%PDF-1.4\n");

            // Object 1: Catalog
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

            // Object 2: Pages
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append("2 0 obj\n<< /Type /Pages /Kids [");
            for (int i = 0; i < pageCount; i++)
            {
                sb.Append($"{3 + i} 0 R ");
            }
            sb.Append($"] /Count {pageCount} >>\nendobj\n");

            // Objects 3..3+pageCount-1: Page objects
            for (int i = 0; i < pageCount; i++)
            {
                offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
                sb.Append($"{3 + i} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>\nendobj\n");
            }

            long xrefStart = Encoding.ASCII.GetByteCount(sb.ToString());
            int totalObjects = 2 + pageCount;
            sb.Append($"xref\n0 {totalObjects + 1}\n");
            sb.Append("0000000000 65535 f \n");
            foreach (long offset in offsets)
            {
                sb.Append($"{offset:D10} 00000 n \n");
            }

            sb.Append($"trailer\n<< /Size {totalObjects + 1} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
            File.WriteAllText(outputPath, sb.ToString(), Encoding.ASCII);
        }

        private sealed class InMemoryStorageService : IStorageService
        {
            private LibraryStore _store = new();

            public Task<LibraryStore> LoadAsync() => Task.FromResult(_store);

            public Task SaveAsync(LibraryStore store)
            {
                _store = store;
                return Task.CompletedTask;
            }

            public Task UpdateProgressAsync(ReadingProgress progress)
            {
                _store.ProgressByComicId[progress.ComicId] = progress;
                return Task.CompletedTask;
            }

            public Task AddBookmarkAsync(string comicId, Bookmark bookmark) => Task.CompletedTask;

            public Task<ReadingProgress?> GetProgressAsync(string comicId)
            {
                _store.ProgressByComicId.TryGetValue(comicId, out ReadingProgress? progress);
                return Task.FromResult(progress);
            }
        }

        private sealed class StubFileService : IFileService
        {
            private readonly IReadOnlyList<string> _pickedFiles;
            private readonly string? _pickedFolder;

            public StubFileService(IReadOnlyList<string> pickedFiles, string? pickedFolder)
            {
                _pickedFiles = pickedFiles;
                _pickedFolder = pickedFolder;
            }

            public event Action<string>? ImportProgressChanged { add { } remove { } }

            public Task<IReadOnlyList<string>> PickComicFilesAsync() => Task.FromResult(_pickedFiles);
            public Task<string?> PickFolderAsync() => Task.FromResult(_pickedFolder);
            public IReadOnlyList<string> GetComicFilesInFolder(string folderPath) => Array.Empty<string>();
            public Task<string?> PickImageFileAsync() => Task.FromResult<string?>(null);

            public ComicFormat DetectFormat(string filePath)
            {
                string ext = Path.GetExtension(filePath);
                if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return ComicFormat.Pdf;
                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) return ComicFormat.Zip;
                if (ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase)) return ComicFormat.Cbz;
                return ComicFormat.Unknown;
            }

            public Task<string> SaveCoverImageAsync(string comicId, Bitmap coverImage) => Task.FromResult(string.Empty);
            public Task<string> SaveCustomThumbnailBitmapAsync(string comicId, Bitmap coverImage) => Task.FromResult(string.Empty);
            public Task<string> SaveCustomThumbnailAsync(string comicId, string sourceImagePath) => Task.FromResult(string.Empty);
        }
    }
}
