using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Uploads;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Uploads;

/// <summary>
/// The receipts of uploads in the registry database: one request at a time holds an upload id, the outcome is read after a
/// restart, the hold of a request that stopped runs out so its id is free again, a running request renews its hold, and the
/// nightly cleanup deletes the receipts past their lifetime only.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UploadReceiptStoreTests"
/// </summary>
[TestFixture]
public sealed class UploadReceiptStoreTests
{
    private static readonly UploadReceiptKey Key = new("org", "ds", "upload-0001-abcd");

    private FakeTime _time = null!;
    private TestReceiptStore _db = null!;
    private DatabaseUploadReceiptStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _time = new FakeTime(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc));
        _db = new TestReceiptStore(new UploadSettings { ReceiptHours = 24 }, _time);
        _store = _db.Store;
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private UploadReceiptRecord Row()
    {
        using var context = _db.NewContext();
        return context.UploadReceipts.AsNoTracking().Single();
    }

    [Test]
    public async Task ANewId_IsHeldByTheFirstClaim_AndAnotherClaimSeesItInProgress()
    {
        (await _store.ClaimAsync(Key)).ShouldBeNull();

        var second = await _store.ClaimAsync(Key);

        second.ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Receiving);
        (await _store.GetAsync(Key)).ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Receiving);
    }

    [Test]
    public async Task ClaimsOfOneIdAtTheSameMoment_LetOneRequestHoldIt()
    {
        var claims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => _store.ClaimAsync(Key))));

        claims.Count(c => c == null).ShouldBe(1);
        claims.Where(c => c != null).ShouldAllBe(c => c!.State == UploadReceiptState.Receiving);
    }

    [Test]
    public async Task TheOutcome_IsReadByAStoreThatStartedAgain()
    {
        await _store.ClaimAsync(Key);
        var entry = new Models.DTO.EntryDto { Path = "one.txt", Hash = "abc", Type = EntryType.Generic };
        await _store.SetAsync(Key, UploadReceiptState.Done, [new Models.DTO.UploadPartResultDto { Path = "one.txt", Entry = entry }]);

        var restarted = _db.Restarted();

        var receipt = (await restarted.GetAsync(Key)).ShouldNotBeNull();
        receipt.State.ShouldBe(UploadReceiptState.Done);
        receipt.Results!.Single().Entry!.Path.ShouldBe("one.txt");
        (await restarted.ClaimAsync(Key)).ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Done);

        // The request that answered 503 may record its failure after the late index write completed the upload
        await restarted.SetAsync(Key, UploadReceiptState.Failed, status: 503, error: "late");
        (await restarted.GetAsync(Key)).ShouldNotBeNull().Results!.Single().Entry!.Path.ShouldBe("one.txt");
    }

    [Test]
    public async Task TheIdOfARequestThatStopped_IsUnknownOnceItsHoldRunsOut_AndTheNextClaimTakesIt()
    {
        await _store.ClaimAsync(Key);

        _time.Advance(DatabaseUploadReceiptStore.HoldFor - TimeSpan.FromSeconds(1));
        (await _store.ClaimAsync(Key)).ShouldNotBeNull("still held");

        _time.Advance(TimeSpan.FromSeconds(2));
        (await _store.GetAsync(Key)).ShouldBeNull("the client sends the file again");
        (await _store.ClaimAsync(Key)).ShouldBeNull();
        Row().Version.ShouldBe(2);
    }

    [Test]
    public async Task ARenewedHold_KeepsTheIdBusy_PastTheFirstHold()
    {
        await _store.ClaimAsync(Key);

        _time.Advance(DatabaseUploadReceiptStore.HoldFor * 0.75);
        (await _store.RenewAsync(Key)).ShouldBeTrue();
        _time.Advance(DatabaseUploadReceiptStore.HoldFor * 0.75);

        (await _store.ClaimAsync(Key)).ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Receiving);
    }

    [Test]
    public async Task AFailedUpload_IsReadWithItsStatus_AndTakenByTheNextClaim()
    {
        await _store.ClaimAsync(Key);
        await _store.SetAsync(Key, UploadReceiptState.Failed, status: 400, error: new string('x', 5000));

        var failed = (await _store.GetAsync(Key)).ShouldNotBeNull();
        failed.Status.ShouldBe(400);
        failed.Error!.Length.ShouldBe(UploadReceiptRecord.ErrorMaxLength);
        (await _store.RenewAsync(Key)).ShouldBeFalse("nothing is held after the end");

        (await _store.ClaimAsync(Key)).ShouldBeNull();
        Row().Status.ShouldBeNull();
    }

    [Test]
    public async Task AReceiptPastItsLifetime_IsUnknown_AndOnlyItIsDeletedByTheCleanup()
    {
        var old = Key with { UploadId = "upload-old-0001" };
        var running = Key with { UploadId = "upload-running-0001" };
        await _store.ClaimAsync(old);
        await _store.SetAsync(old, UploadReceiptState.Done, []);
        await _store.ClaimAsync(running);

        _time.Advance(TimeSpan.FromHours(25));
        await _store.RenewAsync(running); // a long request that still runs
        (await _store.GetAsync(old)).ShouldBeNull();

        (await _store.RemoveExpiredAsync()).ShouldBe(1);
        using var context = _db.NewContext();
        context.UploadReceipts.Select(r => r.UploadId).ToArray().ShouldBe([running.UploadId]);
    }

    [Test]
    public async Task AnIdThatDiffersInLetterCase_IsAnotherUpload()
    {
        await _store.ClaimAsync(Key);

        (await _store.ClaimAsync(Key with { UploadId = Key.UploadId.ToUpperInvariant() })).ShouldBeNull();
    }

    [Test]
    public async Task TheRequestThatRunsAnUpload_RenewsItsHold_UntilItsContextIsDisposed()
    {
        var tracker = new UploadReceiptTracker(NullLogger<UploadReceiptTracker>.Instance, _store, _time);
        var ctx = TestUploads.Context("org", "ds", "upload-0001-abcd");

        var armed = _time.WhenTimerArmed(DatabaseUploadReceiptStore.RenewEvery);
        (await tracker.BeginAsync(ctx)).ShouldBeTrue();
        await armed;

        // Three renewals take the request past its first hold
        for (var i = 0; i < 6; i++)
        {
            var next = _time.WhenTimerArmed(DatabaseUploadReceiptStore.RenewEvery);
            _time.Advance(DatabaseUploadReceiptStore.RenewEvery);
            await next.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Row().LeaseUntilUtc.ShouldBe(_time.Now + DatabaseUploadReceiptStore.HoldFor);
        (await _store.ClaimAsync(Key)).ShouldNotBeNull("still running after three minutes");

        ctx.Dispose();
        _time.Advance(DatabaseUploadReceiptStore.HoldFor + DatabaseUploadReceiptStore.RenewEvery);
        (await _store.ClaimAsync(Key)).ShouldBeNull("its request ended without an outcome");
    }
}
