using Enkrateia.Core.Crypto;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Models;
using Enkrateia.Core.Persistence;
using Enkrateia.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Enkrateia.Tests;

public sealed class SqliteRepositoryTests
{
    [Fact]
    public async Task SqliteRepository_RoundTripsRulesSettingsAndEncryptedCheckpoints()
    {
        string dbDir = Path.Combine(Path.GetTempPath(), "EnkrateiaSqliteTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, "enkrateia.db");

        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await SqliteSchemaInitializer.InitializeAsync(factory);
            var repo = new SqliteEnkrateiaRepository(factory);

            // 1. Settings
            await repo.SetSettingAsync("onboarding_completed", "true");
            Assert.Equal("true", await repo.GetSettingAsync("onboarding_completed"));

            // 2. App rules (Valorant auto-flagged)
            BlockedAppRule valRule = await repo.UpsertAppRuleAsync(
                AppCategoryTier.Game,
                "VALORANT",
                @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe",
                @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe",
                "RiotAutoScan");

            Assert.True(valRule.IsValorant);
            Assert.Equal("VALORANT-Win64-Shipping.exe", valRule.ExecutableName);

            IReadOnlyList<BlockedAppRule> gameRules = await repo.GetAppRulesAsync(AppCategoryTier.Game);
            Assert.Single(gameRules);

            // 3. Domain rules with automatic apex + www expansion
            IReadOnlyList<DomainRule> savedDomains = await repo.UpsertDomainRuleWithExpansionAsync(
                AppCategoryTier.SocialEntertainment,
                "https://youtube.com/watch?v=123",
                "Video");
            Assert.Equal(2, savedDomains.Count);
            Assert.Contains(savedDomains, d => d.Domain == "youtube.com");
            Assert.Contains(savedDomains, d => d.Domain == "www.youtube.com");

            // 4. Permanent list snapshot
            var parser = new PermanentDomainListParser();
            DomainParseResult parseResult = parser.ParseLines(["0.0.0.0 permanent-example.com"]);
            await repo.RecordPermanentListSnapshotAsync(parseResult);

            // 5. Encrypted session checkpoint persistence & reboot reload
            var clock = new FakeMonotonicClock();
            var protector = new InMemoryCheckpointKeyProtector();
            var timer = new MonotonicSessionTimer(clock, protector);
            SessionPlan plan = SessionPlan.CreateCyclic(TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(15), cycles: 1);
            Guid sessionId = Guid.NewGuid();

            timer.StartNew(sessionId, plan);
            clock.AdvanceMonotonic(TimeSpan.FromMinutes(25));
            EncryptedSessionCheckpoint checkpoint = timer.CreateEncryptedCheckpoint(EnforcementState.StudyLocked, null, 3);

            await repo.SaveEncryptedCheckpointAsync(checkpoint);
            EncryptedSessionCheckpoint? loaded = await repo.LoadEncryptedCheckpointAsync();
            Assert.NotNull(loaded);
            Assert.Equal(sessionId, loaded!.SessionId);

            await repo.ClearEncryptedCheckpointAsync();
            Assert.Null(await repo.LoadEncryptedCheckpointAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dbDir))
            {
                Directory.Delete(dbDir, recursive: true);
            }
        }
    }
}
