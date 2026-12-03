using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MandiDost.Api.Common;
using MandiDost.Api.DTOs;

namespace MandiDost.Api.Tests;

/// <summary>Blocking a person (Google Play's rule for apps where people post and chat).</summary>
public class BlockTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];

    private async Task<(HttpClient Client, int Id)> UserAsync(string name = "محمد اکرم")
    {
        var client = factory.CreateClient();
        var auth = await client.RegisterAsync(name: name);
        return (client.WithToken(auth.AccessToken), auth.User.Id);
    }

    private static async Task<T> Read<T>(HttpResponseMessage res) => (await res.Content.ReadFromJsonAsync<T>(Json))!;

    private static async Task<int> PublishCowAsync(HttpClient seller)
    {
        var listing = await Read<ListingDetailDto>(await seller.PostAsJsonAsync("/api/listings", new
        {
            categoryId = 1, locationId = 1, title = "دودھ والی گائے", price = 280_000, priceUnit = "perItem",
            quantity = 1, quantityUnit = "head", purposes = new[] { "dairy" },
            livestock = new { gender = "female", teeth = "two" },
        }));
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Jpeg);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "cow.jpg");
        (await seller.PostAsync($"/api/listings/{listing.Id}/media", form)).EnsureSuccessStatusCode();
        (await seller.PostAsync($"/api/listings/{listing.Id}/publish", null)).EnsureSuccessStatusCode();
        return listing.Id;
    }

    private static async Task<int> PostRequestAsync(HttpClient buyer)
    {
        var res = await buyer.PostAsJsonAsync("/api/purchase-requests", new
        {
            categoryId = 3, purpose = "meatSupply", locationId = 1, quantity = 10, quantityUnit = "head", frequency = "weekly",
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Read<PurchaseRequestDetailDto>(res)).Id;
    }

    [Fact]
    public async Task Blocking_stops_chat_both_ways_and_unblocking_restores_it()
    {
        var (seller, sellerId) = await UserAsync("بیچنے والا");
        var (buyer, buyerId) = await UserAsync("تنگ کرنے والا");
        var cowId = await PublishCowAsync(seller);
        var chat = await Read<ChatSummaryDto>(await buyer.PostAsJsonAsync("/api/chats", new { listingId = cowId }));
        Assert.True(chat.CanReply);
        (await buyer.PostAsJsonAsync($"/api/chats/{chat.Id}/messages", new { text = "سلام" })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await seller.PostAsync($"/api/users/{buyerId}/block", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await seller.PostAsync($"/api/users/{buyerId}/block", null)).StatusCode); // twice is fine

        // The blocked person can't write or start again; the one who blocked can't either (until unblocking)
        var send = await buyer.PostAsJsonAsync($"/api/chats/{chat.Id}/messages", new { text = "جواب دو" });
        Assert.Equal(HttpStatusCode.Forbidden, send.StatusCode);
        Assert.Equal(ErrorCodes.Blocked, await send.ErrorCodeAsync());
        Assert.Equal(ErrorCodes.Blocked, await (await buyer.PostAsJsonAsync("/api/chats", new { listingId = cowId })).ErrorCodeAsync());
        Assert.Equal(ErrorCodes.Blocked, await (await seller.PostAsJsonAsync($"/api/chats/{chat.Id}/messages", new { text = "x" })).ErrorCodeAsync());

        // The chat leaves the blocker's list and unread count; the other side sees it read-only
        Assert.DoesNotContain(await Read<List<ChatSummaryDto>>(await seller.GetAsync("/api/chats")), c => c.Id == chat.Id);
        Assert.Equal(0, await seller.GetFromJsonAsync<int>("/api/chats/unread-count"));
        var detail = await Read<ChatDetailDto>(await buyer.GetAsync($"/api/chats/{chat.Id}"));
        Assert.False(detail.Chat.CanReply);

        var list = await Read<List<BlockedUserDto>>(await seller.GetAsync("/api/users/me/blocked"));
        Assert.Equal("تنگ کرنے والا", Assert.Single(list).FullName);

        Assert.Equal(HttpStatusCode.NoContent, (await seller.DeleteAsync($"/api/users/{buyerId}/block")).StatusCode);
        Assert.Empty(await Read<List<BlockedUserDto>>(await seller.GetAsync("/api/users/me/blocked")));
        (await buyer.PostAsJsonAsync($"/api/chats/{chat.Id}/messages", new { text = "معذرت" })).EnsureSuccessStatusCode();
        Assert.Contains(await Read<List<ChatSummaryDto>>(await seller.GetAsync("/api/chats")), c => c.Id == chat.Id && c.CanReply);
        _ = sellerId;
    }

    [Fact]
    public async Task Blocked_people_disappear_from_each_others_listings_requests_and_profile()
    {
        var (seller, sellerId) = await UserAsync("بیچنے والا");
        var (buyer, buyerId) = await UserAsync("خریدار");
        var cowId = await PublishCowAsync(seller);
        var requestId = await PostRequestAsync(buyer);

        (await buyer.PostAsync($"/api/users/{sellerId}/block", null)).EnsureSuccessStatusCode();

        // Buyer (blocker) no longer sees the seller's cow; the seller no longer sees the buyer's requirement
        var buyerSees = await Read<PagedResult<ListingSummaryDto>>(await buyer.GetAsync($"/api/listings?sellerId={sellerId}"));
        Assert.Empty(buyerSees.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await buyer.GetAsync($"/api/listings/{cowId}")).StatusCode);
        var sellerSees = await Read<PagedResult<PurchaseRequestSummaryDto>>(await seller.GetAsync("/api/purchase-requests"));
        Assert.DoesNotContain(sellerSees.Items, r => r.Id == requestId);
        Assert.Equal(HttpStatusCode.NotFound, (await seller.GetAsync($"/api/purchase-requests/{requestId}")).StatusCode);

        // No offers across a block
        var offer = await seller.PostAsJsonAsync($"/api/purchase-requests/{requestId}/offers", new { price = 50_000, priceUnit = "perItem" });
        Assert.Equal(ErrorCodes.Blocked, await offer.ErrorCodeAsync());

        // Profiles: the blocker still sees the person (to unblock); the blocked person gets "not found"
        var profile = await Read<PublicProfileDto>(await buyer.GetAsync($"/api/users/{sellerId}"));
        Assert.True(profile.BlockedByMe);
        Assert.False(profile.CanReview);
        Assert.Equal(HttpStatusCode.NotFound, (await seller.GetAsync($"/api/users/{buyerId}")).StatusCode);

        // Visitors who are not signed in are unaffected
        var anon = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/listings/{cowId}")).StatusCode);
    }

    [Fact]
    public async Task You_cannot_block_yourself_or_a_missing_user()
    {
        var (me, myId) = await UserAsync();
        Assert.Equal(ErrorCodes.BlockSelf, await (await me.PostAsync($"/api/users/{myId}/block", null)).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await me.PostAsync("/api/users/999999/block", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsync($"/api/users/{myId}/block", null)).StatusCode);
    }
}
