using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml.Linq;

static class FugleTests {
    static XElement Read(string json) { return FugleJson.Read(Encoding.UTF8.GetBytes(json)); }

    static void Check(bool condition, string name) {
        if (!condition) throw new Exception("Fugle: " + name);
    }

    public static void Run() {
        var taipei = new DateTime(2026, 12, 18, 16, 0, 0);
        var now = new DateTimeOffset(taipei, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        long time = now * 1000;
        var catalog = new FugleCatalog();
        catalog.Add(Read("{\"data\":[{\"symbol\":\"TMFA7\",\"settlementDate\":\"2027-01-20\"},"
            + "{\"symbol\":\"TMFA7/B7\"}]}"), "TMF", true, taipei);
        catalog.Add(Read("{\"data\":[{\"symbol\":\"TXO28800A7\"},{\"symbol\":\"TXO28800M7\"},"
            + "{\"symbol\":\"TX128800A7\"}]}"), "TXO", false, taipei);
        Check(catalog.Futures.Count == 1 && catalog.Futures[0].Month == "202701"
            && catalog.Has("TMFA7", true) && !catalog.Has("TMFA7", false), "futures by contract and session");
        Check(catalog.Options.Count == 2 && catalog.Options[1].Side == "put"
            && catalog.Options[0].Multiplier == 50, "monthly options exclude weeklies");
        Check(FugleJson.Field(Read("{\"key\":" + FugleJson.Quote("a\"b\\c") + "}"), "key") == "a\"b\\c",
            "credentials are JSON escaped");

        var trades = new List<FugleTrade>();
        var books = new List<FugleQuote>();
        var subscriptions = new List<FugleSubscription>();
        var messages = new FugleMessages { Acknowledged = subscriptions.Add, Book = books.Add, Trade = trades.Add };
        messages.Read(Read("{\"event\":\"subscribed\",\"data\":[{\"id\":\"1\",\"channel\":\"books\","
            + "\"symbol\":\"TMFA7\",\"afterHours\":true}]}"), now);
        Check(subscriptions.Count == 1 && subscriptions[0].Key == "TMFA7|books|night", "batch night acknowledgment");
        messages.Read(Book("data", time, false), now);
        messages.Read(Book("snapshot", time - 1000, false), now);
        messages.Read(Book("data", time + 1000, true), now);
        Check(books.Count == 1 && books[0].Bid == 28799 && books[0].AskSize == 4, "five-level best prices and stale/trial quote rejection");
        messages.Read(Trade("snapshot", time, 5, false), now);
        messages.Read(Trade("data", time, 5, true), now);
        messages.Read(Trade("data", time - 61000000, 4, false), now);
        messages.Read(Trade("data", time, 5, false), now);
        messages.Read(Trade("data", time, 5, false), now);
        messages.Read(Trade("data", time - 1000, 4, false), now);
        Check(trades.Count == 2 && trades[0].Size == 299 && trades[1].Size == 300
            && trades[1].Time == now, "batched trades, exchange microseconds, and snapshot/trial/duplicate rejection");
        try {
            messages.Read(Read("{\"event\":\"error\",\"code\":1001}"), now);
            throw new Exception("Fugle: subscription limit must be surfaced");
        } catch (IOException ex) { Check(ex.Message.Contains("上限"), "subscription limit error"); }
    }

    static XElement Trade(string kind, long time, long serial, bool trial) {
        return Read("{\"event\":\"" + kind + "\",\"channel\":\"trades\",\"data\":{\"type\":\"FUTURE_AH\","
            + "\"symbol\":\"TMFA7\",\"time\":" + time + ",\"serial\":" + serial
            + (trial ? ",\"isTrial\":true" : "")
            + ",\"trades\":[{\"price\":28800,\"size\":299},{\"price\":28801,\"size\":300}]}}");
    }

    static XElement Book(string kind, long time, bool trial) {
        return Read("{\"event\":\"" + kind + "\",\"channel\":\"books\",\"data\":{\"type\":\"FUTURE_AH\","
            + "\"symbol\":\"TMFA7\",\"time\":" + time + (trial ? ",\"isTrial\":true" : "")
            + ",\"bids\":[{\"price\":28799,\"size\":3},{\"price\":28798,\"size\":5}],"
            + "\"asks\":[{\"price\":28800,\"size\":4},{\"price\":28802,\"size\":6}]}}");
    }
}
