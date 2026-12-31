using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using System.Runtime.Serialization.Json;

sealed class FugleCatalog {
    public readonly List<MonthlyContract> Futures = new List<MonthlyContract>();
    public readonly List<OptionDescriptor> Options = new List<OptionDescriptor>();
    readonly HashSet<string> day = new HashSet<string>(StringComparer.Ordinal);
    readonly HashSet<string> night = new HashSet<string>(StringComparer.Ordinal);

    public bool Has(string symbol, bool afterHours) {
        return (afterHours ? night : day).Contains(symbol);
    }

    public void Add(XElement response, string product, bool afterHours, DateTime taipei) {
        var entries = response.Element("data");
        if (entries == null || (string)entries.Attribute("type") != "array")
            throw new IOException("富果商品清單格式不符。");
        foreach (var item in entries.Elements()) {
            string code = FugleJson.Field(item, "symbol");
            string settlement = FugleJson.Field(item, "settlementDate");
            if (product == "TXO") {
                var option = OptionDescriptor.Parse(code, settlement, 0, "");
                if (option == null || option.Prefix != product) continue;
                if (!Options.Any(c => c.Symbol == code)) Options.Add(option);
            } else {
                var future = MonthlyContract.Parse(code, settlement, taipei);
                if (future == null || future.Prefix != product) continue;
                if (!Futures.Any(c => c.Symbol == code)) Futures.Add(future);
            }
            (afterHours ? night : day).Add(code);
        }
    }
}

static class FugleJson {
    public static XElement Read(byte[] bytes) {
        using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, XmlDictionaryReaderQuotas.Max))
            return XElement.Load(reader);
    }

    public static string Field(XElement data, string key) {
        return data == null ? "" : (string)data.Element(key) ?? "";
    }

    public static long Integer(XElement data, string key) {
        long value;
        return long.TryParse(Field(data, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
    }

    public static double Price(XElement data, string key) {
        double value;
        return double.TryParse(Field(data, key), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && value > 0 && !double.IsInfinity(value) ? value : 0;
    }

    public static string Quote(string value) {
        return "\"" + string.Concat(value.Select(c => c < 32 || c == '"' || c == '\\'
            ? "\\u" + ((int)c).ToString("x4") : c.ToString())) + "\"";
    }
}

sealed class FugleSubscription {
    public string Symbol, Channel;
    public bool AfterHours;
    public string Key { get { return KeyFor(Symbol, Channel, AfterHours); } }
    public static string KeyFor(string symbol, string channel, bool afterHours) {
        return symbol + "|" + channel + (afterHours ? "|night" : "|day");
    }
}

sealed class FugleQuote {
    public string Symbol;
    public double Bid, Ask;
    public int BidSize, AskSize;
    public long Time;
}

sealed class FugleTrade {
    public string Symbol;
    public double Price;
    public int Size;
    public long Time;
}

sealed class FugleMessages {
    readonly Dictionary<string, Tuple<long, long>> newest = new Dictionary<string, Tuple<long, long>>();
    public Action<FugleSubscription> Acknowledged = delegate {};
    public Action<FugleQuote> Book = delegate {};
    public Action<FugleTrade> Trade = delegate {};

    public void Read(XElement message, long now) {
        string kind = FugleJson.Field(message, "event");
        var data = message.Element("data");
        if (kind == "heartbeat" || kind == "pong") return;
        if (kind == "error") throw FugleFeed.ProtocolError(message);
        if (data == null) return;
        if (kind == "subscribed") {
            var rows = (string)data.Attribute("type") == "array" ? data.Elements() : new[] { data };
            foreach (var row in rows)
                Acknowledged(new FugleSubscription { Symbol = FugleJson.Field(row, "symbol"),
                    Channel = FugleJson.Field(row, "channel"), AfterHours = FugleJson.Field(row, "afterHours") == "true" });
            return;
        }
        if (kind != "snapshot" && kind != "data" || FugleJson.Field(data, "isTrial") == "true") return;
        string channel = FugleJson.Field(message, "channel");
        if (channel != "books" && (channel != "trades" || kind == "snapshot")) return;
        string symbol = FugleJson.Field(data, "symbol");
        string type = FugleJson.Field(data, "type");
        long micros = FugleJson.Integer(data, "time");
        long millis = micros / 1000;
        if (symbol.Length == 0 || millis <= 0 || millis < now - 60000 || millis > now + 5000) return;
        var taipei = DateTimeOffset.FromUnixTimeMilliseconds(millis).ToOffset(TimeSpan.FromHours(8));
        bool night = taipei.Hour >= 15 || taipei.Hour < 5 || taipei.TimeOfDay == TimeSpan.FromHours(5);
        if (type != (night ? "FUTURE_AH" : "FUTURE") && type != (night ? "OPTION_AH" : "OPTION")) return;

        string key = FugleSubscription.KeyFor(symbol, channel, night);
        long serial = FugleJson.Integer(data, "serial");
        Tuple<long, long> previous;
        if (newest.TryGetValue(key, out previous) && (micros < previous.Item1
            || (micros == previous.Item1 && (serial <= previous.Item2 || kind == "snapshot")))) return;
        newest[key] = Tuple.Create(micros, serial);

        if (channel == "books") {
            var bid = data.Elements("bids").Elements().FirstOrDefault();
            var ask = data.Elements("asks").Elements().FirstOrDefault();
            Book(new FugleQuote { Symbol = symbol, Time = millis,
                Bid = FugleJson.Price(bid, "price"), Ask = FugleJson.Price(ask, "price"),
                BidSize = Size(bid), AskSize = Size(ask) });
            return;
        }
        foreach (var entry in data.Elements("trades").Elements()) {
            double price = FugleJson.Price(entry, "price");
            int size = Size(entry);
            if (price > 0 && size > 0) Trade(new FugleTrade { Symbol = symbol, Time = millis, Price = price, Size = size });
        }
    }

    static int Size(XElement entry) {
        long size = FugleJson.Integer(entry, "size");
        return size > 0 && size <= int.MaxValue ? (int)size : 0;
    }
}

sealed class FugleFeed : IDisposable {
    const string Rest = "https://api.fugle.tw/marketdata/v1.0/futopt/intraday/tickers";
    static readonly Uri Streaming = new Uri("wss://api.fugle.tw/marketdata/v1.1/futopt/streaming");
    readonly ClientWebSocket socket = new ClientWebSocket();
    readonly SemaphoreSlim writer = new SemaphoreSlim(1);
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    readonly CancellationToken token;
    readonly FugleMessages messages;
    int disposed;

    public FugleFeed(FugleMessages messages) {
        this.messages = messages;
        token = stop.Token;
    }

    public async Task<FugleCatalog> Catalog(string key) {
        using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })) {
            http.Timeout = TimeSpan.FromSeconds(15);
            http.DefaultRequestHeaders.Add("X-API-KEY", key);
            var products = new[] { "TXF", "MXF", "TMF", "TXO" };
            var responses = await Task.WhenAll(
                from product in products
                from night in new[] { false, true }
                select ReadCatalog(http, product, night)).ConfigureAwait(false);
            var result = new FugleCatalog();
            var now = DateTime.UtcNow.AddHours(8);
            foreach (var response in responses)
                result.Add(response.Item1, response.Item2, response.Item3, now);
            return result;
        }
    }

    async Task<Tuple<XElement, string, bool>> ReadCatalog(HttpClient http, string product, bool night) {
        string query = "?exchange=TAIFEX&type=" + (product == "TXO" ? "OPTION" : "FUTURE")
            + "&product=" + product + "&session=" + (night ? "AFTERHOURS" : "REGULAR");
        using (var response = await http.GetAsync(Rest + query, token).ConfigureAwait(false)) {
            int code = (int)response.StatusCode;
            if (code == 401 || code == 403) throw new IOException("富果拒絕行情存取。請核對 API Key 與期權行情方案。");
            if (code == 429) throw new IOException("富果已達查詢速率限制，請稍後再試。");
            if (!response.IsSuccessStatusCode) throw new IOException("富果商品清單回應 HTTP " + code + "。");
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return Tuple.Create(FugleJson.Read(bytes), product, night);
        }
    }

    public async Task Connect(string key) {
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(Streaming, timeout.Token).ConfigureAwait(false);
            await Send("{\"event\":\"auth\",\"data\":{\"apikey\":" + FugleJson.Quote(key) + "}}", timeout.Token).ConfigureAwait(false);
            while (true) {
                var response = await Receive(timeout.Token).ConfigureAwait(false);
                string kind = FugleJson.Field(response, "event");
                if (kind == "authenticated") return;
                if (kind == "error") throw ProtocolError(response);
            }
        }
    }

    public async Task Run() {
        while (!token.IsCancellationRequested) {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                timeout.CancelAfter(TimeSpan.FromSeconds(75));
                var message = await Receive(timeout.Token).ConfigureAwait(false);
                messages.Read(message, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
        }
    }

    public async Task Subscribe(IEnumerable<FugleSubscription> items) {
        foreach (var group in items.GroupBy(item => new { item.Channel, item.AfterHours })) {
            string symbols = string.Join(",", group.Select(i => FugleJson.Quote(i.Symbol)).Distinct());
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await Send("{\"event\":\"subscribe\",\"data\":{\"channel\":"
                    + FugleJson.Quote(group.Key.Channel) + ",\"symbols\":[" + symbols + "],\"afterHours\":"
                    + (group.Key.AfterHours ? "true" : "false") + "}}", timeout.Token).ConfigureAwait(false);
            }
        }
    }

    async Task Send(string message, CancellationToken cancellation) {
        await writer.WaitAsync(cancellation).ConfigureAwait(false);
        try {
            await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message)),
                WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);
        } finally { writer.Release(); }
    }

    async Task<XElement> Receive(CancellationToken cancellation) {
        var buffer = new byte[8192];
        using (var stream = new MemoryStream()) {
            WebSocketReceiveResult part;
            do {
                part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text) throw new IOException("富果已關閉行情連線。");
                if (stream.Length + part.Count > 1024 * 1024) throw new IOException("富果行情訊息超過大小限制。");
                stream.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            return FugleJson.Read(stream.ToArray());
        }
    }

    public static IOException ProtocolError(XElement message) {
        long code = FugleJson.Integer(message, "code");
        if (code == 1000) return new IOException("富果金鑰驗證失敗，請確認 API Key 與期權行情權限。");
        if (code == 1001) return new IOException("富果訂閱數已達方案上限。");
        return new IOException("富果行情服務回報錯誤（代碼 " + code + "）。");
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        socket.Dispose();
        stop.Dispose();
    }
}
