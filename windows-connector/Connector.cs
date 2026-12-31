using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Linq;
using System.Windows.Forms;
using System.Threading.Tasks;

class Candle { public long time; public double open, high, low, close; public long volume; }
class TradeRecord { public long seq, receipt; public double price,multiplier; public decimal? premiumAmount; public int qty; public string side,symbol,kind; }
class FutureFeed { public string symbol,name,error="";public double bid,ask,last,multiplier;public long quoteReceipt,lastReceipt; }
class Connector : Form {
 TextBox password=new TextBox();
 Button login=new Button(), subscribe=new Button(), view=new Button(), phone=new Button();
 Label results=new Label();
 ComboBox monthRule=new ComboBox(); Button historyDownload=new Button(),historyImport=new Button(); FileStream historyLock; MarketArchive archive; TaifexDailyStore daily; TickHistory ticks=new TickHistory();string archiveRoot="",currentMonth="",cachedHistory="null";bool historyBusy=false; System.Threading.Timer archiveTimer; readonly Dictionary<string,FutureFeed> futureFeeds=new Dictionary<string,FutureFeed>();
 ComboBox optionSeries=new ComboBox(); readonly OptionChain optionChain=new OptionChain(); string chosenOptionGroup=""; bool optionPlanQueued=false;
 ComboBox contracts=new ComboBox(); Label status=new Label(), last=new Label();
 FugleFeed feed; FugleCatalog catalog; string apiKey;
 readonly HashSet<string> pending=new HashSet<string>(StringComparer.Ordinal);
 readonly object gate=new object(); readonly List<Candle> bars=new List<Candle>();
 readonly string feedId=Guid.NewGuid().ToString("N"); readonly List<TradeRecord> trades=new List<TradeRecord>(); long tradeSeq=0;
 string symbol="", state="尚未登入", matchTime=""; volatile bool authenticated=false, subscribed=false; long lastReceipt=0;
 long quoteReceipt=0, tradeCallbacks=0, selectedTrades=0, testTrades=0, bookCallbacks=0; double bid=0,ask=0; string lastTradeSymbol="";
 TcpListener server; volatile bool closing=false; System.Windows.Forms.Timer rolloverTimer;
 readonly object phoneGate=new object(); MobileServer mobileServer; Process tunnelProcess; string phoneUrl="",phoneState="尚未啟動手機同步"; bool phoneStarting=false;
 int localPort=8765;
 [STAThread] static void Main() { ServicePointManager.SecurityProtocol=SecurityProtocolType.SystemDefault; Application.EnableVisualStyles(); Application.Run(new Connector()); }
 public Connector() {
  Text="富果行情連接 · 僅接收行情"; Width=620; Height=590; Font=new Font("Microsoft JhengHei",10);
  Controls.Add(new Label(){Text="富果 API Key",Left=20,Top=25,Width=115});
  password.SetBounds(140,20,420,28);password.UseSystemPasswordChar=true;Controls.Add(password);
  login.Text="1. 登入行情";login.SetBounds(20,65,150,35);login.Click+=(sender,args)=>Login();Controls.Add(login);
  results.SetBounds(20,115,540,40);results.Text="請輸入有期權行情權限的富果 API Key。";Controls.Add(results);
  contracts.SetBounds(20,160,380,30);contracts.DropDownStyle=ComboBoxStyle.DropDownList;Controls.Add(contracts);
  subscribe.Text="2. 訂閱商品";subscribe.SetBounds(410,160,150,30);subscribe.Enabled=false;subscribe.Click+=(s,e)=>Subscribe();Controls.Add(subscribe);
  Controls.Add(new Label(){Text="選擇權組別",Left=20,Top=355,Width=110});optionSeries.SetBounds(140,205,420,30);optionSeries.DropDownStyle=ComboBoxStyle.DropDownList;optionSeries.Enabled=false;Controls.Add(optionSeries);
  Controls.Add(new Label(){Text="月份規則",Left=20,Top=390,Width=110});monthRule.SetBounds(140,240,420,30);monthRule.DropDownStyle=ComboBoxStyle.DropDownList;monthRule.Items.AddRange(new object[]{"近月：結算後換到下一月","日曆當月：缺商品時提示"});monthRule.SelectedIndex=0;monthRule.SelectedIndexChanged+=(sender,args)=>{if(catalog!=null&&!subscribed)AutoContracts();};Controls.Add(monthRule);
  status.SetBounds(20,295,560,48);status.Text=state;Controls.Add(status);
  last.SetBounds(20,355,560,40);last.Text="登入資料只保留於本次程式記憶體，不儲存檔案。";Controls.Add(last);
  view.Text="3. 開啟看盤";view.SetBounds(410,65,150,35);view.Enabled=false;view.Click+=(s,e)=>System.Diagnostics.Process.Start("http://127.0.0.1:"+localPort+"/?mode=live");Controls.Add(view);
  phone.Text="4. 手機外網同步";phone.SetBounds(185,65,210,35);phone.Enabled=false;phone.Click+=(sender,args)=>StartPhone();Controls.Add(phone);
  historyDownload.Text="5. 回補近一週資料";historyDownload.SetBounds(20,405,250,35);historyDownload.Enabled=false;historyDownload.Click+=(sender,args)=>DownloadHistory();Controls.Add(historyDownload);historyImport.Text="匯入期交所 CSV／ZIP";historyImport.SetBounds(290,405,270,35);historyImport.Enabled=false;historyImport.Click+=(sender,args)=>ImportHistory();Controls.Add(historyImport);
  rolloverTimer=new System.Windows.Forms.Timer(){Interval=60000};
  rolloverTimer.Tick+=(sender,args)=>CheckRollover();
  login.Enabled=false;Shown+=(sender,args)=>{InitializeHistory();rolloverTimer.Start();};
  FormClosing+=(s,e)=>{closing=true;rolloverTimer.Stop();StopFeed();apiKey=null;if(archiveTimer!=null)archiveTimer.Dispose();if(archive!=null)archive.Flush();if(historyLock!=null)historyLock.Dispose();if(mobileServer!=null)mobileServer.Dispose();if(tunnelProcess!=null)try{if(!tunnelProcess.HasExited)tunnelProcess.Kill();}catch(Exception){}if(server!=null)server.Stop();};
 }
 void UI(Action a){if(!closing&&!IsDisposed)try{BeginInvoke(a);}catch(InvalidOperationException){}}
 void SetState(string text){lock(gate)state=text;UI(()=>status.Text=text);}
 void Login(){
  string key=password.Text.Trim();
  if(key.Length==0){MessageBox.Show("請輸入有期權行情權限的富果 API Key。");return;}
  password.Clear();
  Connect(key,false);
 }

 async void Connect(string key,bool resume){
  StopFeed();
  password.Enabled=login.Enabled=subscribe.Enabled=false;
  SetState("正在向富果查詢期權商品清單…");
  FugleFeed connection=null;
  var messages=new FugleMessages();
  messages.Acknowledged=item=>UI(()=>{if(feed==connection)Acknowledge(item);});
  messages.Book=quote=>{lock(gate){if(feed==connection&&subscribed)Book(quote);}};
  messages.Trade=trade=>{lock(gate){if(feed==connection&&subscribed)Trade(trade);}};
  connection=new FugleFeed(messages);
  lock(gate)feed=connection;
  try{
   if(server==null)StartServer();
   var contractsFromFugle=await connection.Catalog(key);
   if(closing||feed!=connection)return;
   SetState("富果商品清單已收到，正在驗證 WebSocket 金鑰…");
   await connection.Connect(key);
   if(closing||feed!=connection)return;
   apiKey=key;catalog=contractsFromFugle;authenticated=true;
   if(AutoContracts()){
    if(resume)Subscribe();
    else SetState("富果金鑰驗證成功，請按「2. 訂閱商品」。");
   }
   monthRule.Enabled=!subscribed;
   await connection.Run();
  }catch(Exception ex){Disconnect(connection,ex);}
 }

 void StopFeed(){
  FugleFeed previous;
  lock(gate){
   previous=feed;feed=null;authenticated=false;subscribed=false;
  }
  if(previous!=null)previous.Dispose();
  pending.Clear();
 }

 void Disconnect(FugleFeed connection,Exception ex){
  if(closing||feed!=connection)return;
  StopFeed();
  apiKey=null;
  password.Enabled=login.Enabled=monthRule.Enabled=true;subscribe.Enabled=false;
  string reason=ex is IOException?ex.Message:ex is OperationCanceledException?"富果連線或行情回應逾時。":"富果連線失敗（"+ex.GetType().Name+"）。";
  SetState(reason+" 請重新輸入 API Key 登入。");
 }

 void InitializeHistory(){SetState("正在讀取本機歷史，完成後可登入…");var thread=new Thread(()=>{try{archiveRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TanyaSiteMarketHistory");Directory.CreateDirectory(archiveRoot);historyLock=new FileStream(Path.Combine(archiveRoot,"connector.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);archive=new MarketArchive(archiveRoot);daily=new TaifexDailyStore(archiveRoot);archiveTimer=new System.Threading.Timer(_=>{if(!closing){archive.Flush();RefreshHistory();}},null,60000,60000);SetState("歷史保存已啟用；請登入行情");}catch(Exception ex){archive=null;daily=null;if(historyLock!=null){historyLock.Dispose();historyLock=null;}SetState("歷史初始化失敗："+ex.GetType().Name+"；可登入但未保存資料");}UI(()=>login.Enabled=true);});thread.IsBackground=true;thread.Start();}
 bool AutoContracts(){
  var main=MonthlyContract.Choose(catalog.Futures,DateTime.UtcNow.AddHours(8),monthRule.SelectedIndex==0);
  contracts.Items.Clear();optionSeries.Items.Clear();
  contracts.Enabled=false;optionSeries.Enabled=false;
  if(main==null){
   currentMonth="";chosenOptionGroup="";subscribe.Enabled=false;
   results.Text="沒有可交易的當月／近月大台，請確認月份規則與行情權限。";
   SetState(results.Text);return false;
  }
  contracts.Items.Add("期貨 | "+main.Symbol);contracts.SelectedIndex=0;
  results.Text="自動選擇 "+main.Month+"，大小微台與月選使用同月份。";
  currentMonth=main.Month;
  chosenOptionGroup="TXO · "+main.Month.Substring(0,4)+"-"+main.Month.Substring(4,2);
  if(MonthlyOptions().Any()){optionSeries.Items.Add(chosenOptionGroup);optionSeries.SelectedIndex=0;}
  subscribe.Enabled=authenticated&&!subscribed;
  return true;
 }

 IEnumerable<OptionDescriptor> MonthlyOptions(){
  var now=DateTime.UtcNow.AddHours(8);
  return catalog.Options.Where(c=>MonthlyContract.MonthFor(c.Symbol,now)==currentMonth);
 }

 async void Subscribe(){
  if(!authenticated||subscribed||!AutoContracts())return;
  var connection=feed;
  string key=contracts.SelectedItem.ToString().Split(new[]{" | "},StringSplitOptions.None)[1];
  lock(gate){
   symbol=key;bars.Clear();trades.Clear();futureFeeds.Clear();lastReceipt=quoteReceipt=0;bid=ask=0;matchTime="";
   optionPlanQueued=false;optionChain.Plan("",new List<OptionDescriptor>());
   if(archive!=null)foreach(var m in archive.Recent(symbol,600))bars.Add(new Candle(){time=m.time,open=m.open,high=m.high,low=m.low,close=m.close,volume=m.volume});
   foreach(string prefix in new[]{"TXF","MXF","TMF"}){
    string code=MonthlyContract.SymbolFor(prefix,currentMonth);
    futureFeeds[code]=new FutureFeed(){symbol=code,name=prefix=="TXF"?"大台":prefix=="MXF"?"小台":"微台",
     multiplier=prefix=="TXF"?200:prefix=="MXF"?50:10,
     error=catalog.Has(code,false)||catalog.Has(code,true)?"":"富果商品清單沒有此合約"};
   }
   subscribed=true;
  }
  subscribe.Enabled=false;monthRule.Enabled=false;view.Enabled=true;phone.Enabled=true;
  historyDownload.Enabled=historyImport.Enabled=archive!=null&&daily!=null&&!historyBusy;
  SetState("正在訂閱大小微台日夜盤的成交及委託簿。");
  RefreshHistory();
  try{await SendSubscriptions(connection,futureFeeds.Keys.ToList());}
  catch(Exception ex){Disconnect(connection,ex);}
 }

 async Task SendSubscriptions(FugleFeed connection,IEnumerable<string> symbols){
  var plan=(from code in symbols
            from night in new[]{false,true}
            where catalog.Has(code,night)
            from channel in new[]{"trades","books"}
            select new FugleSubscription(){Symbol=code,Channel=channel,AfterHours=night}).ToList();
  foreach(var item in plan)pending.Add(item.Key);
  await connection.Subscribe(plan);
 }

 void Acknowledge(FugleSubscription item){
  if(!pending.Remove(item.Key))return;
  if(pending.Any(k=>k.StartsWith(item.Symbol+"|",StringComparison.Ordinal)))return;
  lock(gate){
   if(!futureFeeds.ContainsKey(item.Symbol))optionChain.Subscription(item.Symbol,true);
   if(item.Symbol==symbol&&lastReceipt==0&&quoteReceipt==0)
    SetState("富果已確認大台訂閱，等待第一筆報價或成交。");
  }
 }

 void QueueOptions(double reference){
  if(optionPlanQueued||chosenOptionGroup.Length==0||reference<=0)return;
  optionPlanQueued=true;
  var connection=feed;
  UI(async ()=>{
   if(feed!=connection||!subscribed)return;
   var plan=OptionChain.Select(MonthlyOptions(),reference,8);
   optionChain.Plan(chosenOptionGroup,plan);
   try{await SendSubscriptions(connection,plan.Select(c=>c.Symbol));RefreshHistory();}
   catch(Exception ex){Disconnect(connection,ex);}
  });
 }

 void Book(FugleQuote book){
  if(closing)return;
  string code=book.Symbol;
  long receipt=book.Time;
  bookCallbacks++;
  if(optionChain.Book(code,book.Bid,book.Ask,book.BidSize,book.AskSize,receipt)){
   if(archive!=null)archive.Quote(code,optionChain.Kind(code),optionChain.Strike(code),book.Bid,book.Ask,receipt);
   return;
  }
  FutureFeed future;
  if(!futureFeeds.TryGetValue(code,out future)||future.quoteReceipt>receipt)return;
  future.bid=book.Bid;future.ask=book.Ask;future.quoteReceipt=receipt;
  if(archive!=null)archive.Quote(code,"future",0,future.bid,future.ask,receipt);
  if(code!=symbol)return;
  bid=future.bid;ask=future.ask;quoteReceipt=receipt;
  if(lastReceipt==0)state="已收到富果真實報價，等待成交";
  if(bid>0&&ask>=bid&&DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-receipt<=3000)QueueOptions((bid+ask)/2);
 }

 void AddTrade(string code,string kind,double strike,double price,int qty,string side,long receipt,double multiplier){decimal? premium=kind!="future"&&multiplier>0?(decimal?)((decimal)price*(decimal)multiplier*qty):null;var t=new TradeRecord(){seq=++tradeSeq,receipt=receipt,price=price,qty=qty,side=side,symbol=code,kind=kind,multiplier=multiplier,premiumAmount=premium};trades.Add(t);if(trades.Count>500)trades.RemoveAt(0);if(archive!=null)archive.Trade(code,kind,strike,price,qty,side,receipt,multiplier,feedId,t.seq);}
 void Trade(FugleTrade trade){
  if(closing)return;
  string code=trade.Symbol;
  long receipt=trade.Time;
  double price=trade.Price;
  int qty=trade.Size;
  tradeCallbacks++;lastTradeSymbol=code;if(code==symbol)selectedTrades++;
  if(optionChain.Trade(code,price,qty,receipt)){
   AddTrade(code,optionChain.Kind(code),optionChain.Strike(code),price,qty,optionChain.Aggressor(code,price,receipt),receipt,optionChain.Multiplier(code));
   return;
  }
  FutureFeed future;
  if(!futureFeeds.TryGetValue(code,out future))return;
  string side="unknown";
  if(future.quoteReceipt>0&&receipt>future.quoteReceipt&&receipt-future.quoteReceipt<=3000&&future.bid>0&&future.ask>future.bid)
   side=price>=future.ask?"buy":price<=future.bid?"sell":"unknown";
  AddTrade(code,"future",0,price,qty,side,receipt,future.multiplier);
  if(receipt<future.lastReceipt)return;
  future.last=price;future.lastReceipt=receipt;
  if(code!=symbol)return;
  long minute=receipt/60000*60000;
  Candle candle=bars.Count==0?null:bars[bars.Count-1];
  if(candle==null||candle.time<minute){
   candle=new Candle(){time=minute,open=price,high=price,low=price,close=price};
   bars.Add(candle);
   if(bars.Count>600)bars.RemoveAt(0);
  }
  if(candle.time==minute){
   candle.high=Math.Max(candle.high,price);candle.low=Math.Min(candle.low,price);candle.close=price;candle.volume+=qty;
  }
  string time=DateTimeOffset.FromUnixTimeMilliseconds(receipt).ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss");
  lastReceipt=receipt;matchTime=time;state="已接收富果真實成交";
  QueueOptions(price);
  UI(()=>last.Text="商品 "+code+" ｜成交 "+price+" ｜單筆 "+qty+" ｜時間 "+time);
 }
 void RefreshHistory(){if(archive==null)return;string main,month;lock(gate){main=symbol;month=currentMonth;}var summary=archive.Summary(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),main);summary.weekly=summary.weekly.Where(a=>MonthlyContract.MonthFor(a.symbol,DateTime.UtcNow.AddHours(8))==month).ToList();cachedHistory=MarketJson.Write(summary);}
 void RestoreBars(){lock(gate){bars.Clear();foreach(var m in archive.Recent(symbol,600))bars.Add(new Candle(){time=m.time,open=m.open,high=m.high,low=m.low,close=m.close,volume=m.volume});}}
 void CheckRollover(){
  if(!authenticated||!subscribed||closing)return;
  var now=DateTime.UtcNow.AddHours(8);
  var main=MonthlyContract.Choose(catalog.Futures,now,monthRule.SelectedIndex==0);
  if(main!=null&&main.Month==currentMonth)return;
  if(monthRule.SelectedIndex!=0){
   StopFeed();apiKey=null;password.Enabled=login.Enabled=monthRule.Enabled=true;
   SetState("日曆當月已到期。可重新登入並選擇近月規則。");return;
  }
  Connect(apiKey,true);
 }
 void DownloadHistory(){if(historyBusy||archive==null||daily==null)return;historyBusy=true;string downloadMonth=currentMonth;historyDownload.Enabled=historyImport.Enabled=false;var thread=new Thread(()=>{try{SetState("歷史回補進行中，即時行情繼續接收…");daily.Download(DateTime.UtcNow.AddHours(8));ticks.Download(DateTime.UtcNow.AddHours(8),downloadMonth,archive);RefreshHistory();RestoreBars();SetState("歷史回補已結束，請在週資料頁確認公布日期與缺口。");}catch(Exception ex){SetState("回補未完成："+ex.GetType().Name+"；可手動匯入官方資料");}finally{historyBusy=false;UI(()=>historyDownload.Enabled=historyImport.Enabled=true);}});thread.IsBackground=true;thread.Start();}
 void ImportHistory(){if(historyBusy||archive==null||daily==null)return;using(var dialog=new OpenFileDialog()){dialog.Filter="期交所 CSV 或 ZIP|*.csv;*.zip";if(dialog.ShowDialog()!=DialogResult.OK)return;string file=dialog.FileName,importMonth=currentMonth;historyBusy=true;historyDownload.Enabled=historyImport.Enabled=false;var thread=new Thread(()=>{try{if(file.EndsWith(".csv",StringComparison.OrdinalIgnoreCase)){string text=MarketCsv.Decode(File.ReadAllBytes(file));var h=MarketCsv.Headers(text.Split(new[]{'\n'},2)[0]);if(MarketCsv.Index(h,"未沖銷契約數","未平倉量")>=0)daily.Import(text,"手動匯入期交所格式 CSV");else ticks.Import(file,importMonth,archive,"手動匯入逐筆 CSV（成交日期／時間）");}else ticks.Import(file,importMonth,archive,"手動匯入逐筆 ZIP（成交日期／時間）");RefreshHistory();RestoreBars();SetState("匯入完成，請查看來源日期與資料涵蓋範圍。");}catch(Exception ex){SetState("匯入失敗："+ex.Message);}finally{historyBusy=false;UI(()=>historyDownload.Enabled=historyImport.Enabled=true);}});thread.IsBackground=true;thread.Start();}}
 string HistoryResponse(string target){var match=Regex.Match(target,@"^/api/history(?:\?date=([0-9]{4}-[0-9]{2}-[0-9]{2})&symbol=([A-Z0-9]+)&session=(all|day|night))?$");if(!match.Success)return "{\"error\":\"歷史查詢參數不符\"}";string date=match.Groups[1].Success?match.Groups[1].Value:DateTime.UtcNow.AddHours(8).ToString("yyyy-MM-dd"),code=match.Groups[2].Success?match.Groups[2].Value:symbol,period=match.Groups[3].Success?match.Groups[3].Value:"all";var result=new ArchiveHistory(){date=date,symbol=code,session=period,minutes=archive==null?new List<ArchiveMinute>():archive.History(code,date,period)};string json=MarketJson.Write(result);var oi=daily==null?new List<OpenInterestWeek>():daily.Week(currentMonth,DateTime.UtcNow.AddHours(8));var ranges=daily==null?new List<ArchiveSession>():daily.Ranges(code);return json.Substring(0,json.Length-1)+",\"openInterest\":"+MarketJson.Write(oi)+",\"officialRanges\":"+MarketJson.Write(ranges)+",\"dailyRecords\":"+MarketJson.Write(daily==null?new List<DailyRecord>():daily.Records(currentMonth))+",\"largeTrades\":"+MarketJson.Write(archive==null?new List<ArchiveBigTrade>():archive.BigHistory(code,date,period,2000))+"}";}

 static string Escape(string s){var b=new StringBuilder();foreach(char c in s){if(c=='"'||c=='\\')b.Append('\\').Append(c);else if(c<32)b.Append("\\u").Append(((int)c).ToString("x4"));else b.Append(c);}return b.ToString();}
 string Snapshot(){lock(gate){var b=new StringBuilder();b.Append("{\"status\":\"").Append(Escape(state)).Append("\",\"symbol\":\"").Append(Escape(symbol)).Append("\",\"connected\":").Append(authenticated?"true":"false").Append(",\"lastReceipt\":").Append(lastReceipt).Append(",\"quoteReceipt\":").Append(quoteReceipt).Append(",\"bid\":").Append(bid.ToString(CultureInfo.InvariantCulture)).Append(",\"ask\":").Append(ask.ToString(CultureInfo.InvariantCulture)).Append(",\"tradeCallbacks\":").Append(tradeCallbacks).Append(",\"selectedTrades\":").Append(selectedTrades).Append(",\"testTrades\":").Append(testTrades).Append(",\"bookCallbacks\":").Append(bookCallbacks).Append(",\"lastTradeSymbol\":\"").Append(Escape(lastTradeSymbol)).Append("\"").Append(",\"matchTime\":\"").Append(Escape(matchTime)).Append("\",\"candles\":[");for(int i=0;i<bars.Count;i++){if(i>0)b.Append(',');var c=bars[i];b.Append("{\"time\":").Append(c.time).Append(",\"open\":").Append(c.open.ToString(CultureInfo.InvariantCulture)).Append(",\"high\":").Append(c.high.ToString(CultureInfo.InvariantCulture)).Append(",\"low\":").Append(c.low.ToString(CultureInfo.InvariantCulture)).Append(",\"close\":").Append(c.close.ToString(CultureInfo.InvariantCulture)).Append(",\"volume\":").Append(c.volume).Append('}');}b.Append("],\"feedId\":\"").Append(feedId).Append("\",\"tradeSeq\":").Append(tradeSeq).Append(",\"trades\":[");for(int i=0;i<trades.Count;i++){if(i>0)b.Append(',');var t=trades[i];b.Append("{\"seq\":").Append(t.seq).Append(",\"receipt\":").Append(t.receipt).Append(",\"price\":").Append(t.price.ToString(CultureInfo.InvariantCulture)).Append(",\"qty\":").Append(t.qty).Append(",\"side\":\"").Append(t.side).Append("\",\"symbol\":\"").Append(Escape(t.symbol??symbol)).Append("\",\"kind\":\"").Append(t.kind??"unknown").Append("\",\"multiplier\":").Append(t.multiplier.ToString(CultureInfo.InvariantCulture)).Append(",\"premiumAmount\":").Append(t.premiumAmount.HasValue?t.premiumAmount.Value.ToString(CultureInfo.InvariantCulture):"null").Append("}");}return b.Append("],\"optionChain\":").Append(optionChain.Json()).Append(",\"historySummary\":").Append(cachedHistory).Append(",\"dailyStatus\":\"").Append(Escape(daily==null?"未初始化":daily.Status)).Append("\",\"tickStatus\":\"").Append(Escape(ticks.Status)).Append("\",\"futureFeeds\":").Append(FutureJson()).Append(",\"alertTrades\":").Append(MarketJson.Write(archive==null?new List<ArchiveBigTrade>():archive.Big(feedId,300))).Append("}").ToString();}}
 string FutureJson(){return "["+string.Join(",",futureFeeds.Values.Select(f=>"{\"symbol\":\""+Escape(f.symbol)+"\",\"name\":\""+f.name+"\",\"last\":"+f.last.ToString(CultureInfo.InvariantCulture)+",\"lastReceipt\":"+f.lastReceipt+",\"error\":\""+Escape(f.error)+"\"}"))+ "]";}
 string PhoneSnapshot(){lock(phoneGate){long expiration=mobileServer==null?0:new DateTimeOffset(mobileServer.Expires).ToUnixTimeMilliseconds();return "{\"state\":\""+Escape(phoneState)+"\",\"url\":\""+Escape(phoneUrl)+"\",\"expires\":"+expiration+"}";}}
 void PhoneState(string text){lock(phoneGate)phoneState=text;UI(()=>phone.Text=phoneUrl.Length>0?"4. 手機配對 QR Code":"4. 手機外網同步");}
 void OpenPhonePage(){UI(()=>Process.Start("http://127.0.0.1:"+localPort+"/phone"));}
 static string FindCloudflared(){var candidates=new List<string>();string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);candidates.Add(Path.Combine(local,"Microsoft","WinGet","Links","cloudflared.exe"));string packages=Path.Combine(local,"Microsoft","WinGet","Packages");if(Directory.Exists(packages))foreach(string folder in Directory.GetDirectories(packages,"Cloudflare.cloudflared*"))foreach(string file in Directory.GetFiles(folder,"cloudflared.exe",SearchOption.AllDirectories))candidates.Add(file);string paths=Environment.GetEnvironmentVariable("PATH")??"";foreach(string folder in paths.Split(';')){if(folder.Length>0)try{candidates.Add(Path.Combine(folder.Trim('"'),"cloudflared.exe"));}catch(ArgumentException){}}foreach(string path in candidates)if(File.Exists(path))return path;return null;}
 bool TunnelAlive(){try{return tunnelProcess!=null&&!tunnelProcess.HasExited;}catch(InvalidOperationException){return false;}}
 void StartPhone(){if(phoneStarting)return;if(TunnelAlive()){OpenPhonePage();return;}phoneStarting=true;phone.Enabled=false;PhoneState("正在啟動 HTTPS 手機通道，首次可能需安裝 Cloudflare 工具…");
  var thread=new Thread(()=>{try{
   if(mobileServer!=null)mobileServer.Dispose();mobileServer=new MobileServer(Snapshot,Path.GetFullPath(".."),HistoryResponse);mobileServer.Start();lock(phoneGate)phoneUrl="";OpenPhonePage();
   string executable=FindCloudflared();if(executable==null){PhoneState("首次安裝 Cloudflare 工具，請查看安裝視窗。套件由 winget 驗證。");string script=Path.GetFullPath("Install-Tunnel.ps1");var installer=Process.Start(new ProcessStartInfo("powershell.exe","-NoProfile -ExecutionPolicy Bypass -File \""+script+"\""){UseShellExecute=true});installer.WaitForExit();if(installer.ExitCode!=0)throw new InvalidOperationException("Cloudflare 安裝未完成。請檢查安裝視窗，必要時更新 Microsoft App Installer。");executable=FindCloudflared();if(executable==null)throw new InvalidOperationException("找不到 cloudflared.exe；請重新啟動工具後再試。");}
   if(closing){mobileServer.Dispose();return;}PhoneState("正在建立臨時 HTTPS 通道，請稍候…");var process=new Process();process.StartInfo=new ProcessStartInfo(executable,"tunnel --no-autoupdate --url http://127.0.0.1:"+mobileServer.Port){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};process.OutputDataReceived+=(sender,args)=>TunnelLine(args.Data);process.ErrorDataReceived+=(sender,args)=>TunnelLine(args.Data);process.EnableRaisingEvents=true;process.Exited+=(sender,args)=>{lock(phoneGate){phoneUrl="";phoneState="手機通道已關閉。請在電腦重新按手機外網同步。";}UI(()=>{phoneStarting=false;phone.Enabled=true;phone.Text="4. 手機外網同步";});};tunnelProcess=process;if(!process.Start())throw new IOException("無法啟動 Cloudflare 通道。");process.BeginOutputReadLine();process.BeginErrorReadLine();
  }catch(Exception ex){if(mobileServer!=null)mobileServer.Dispose();lock(phoneGate){phoneUrl="";phoneState="手機通道啟動失敗："+(ex is InvalidOperationException?ex.Message:ex.GetType().Name)+"。本機行情仍可使用。";}UI(()=>{phoneStarting=false;phone.Enabled=true;});}});thread.IsBackground=true;thread.Start();
 }
 void TunnelLine(string line){if(string.IsNullOrEmpty(line))return;var match=Regex.Match(line,@"https://[a-z0-9-]+\.trycloudflare\.com");if(!match.Success)return;lock(phoneGate){mobileServer.PublicHost=new Uri(match.Value).Host;phoneUrl=mobileServer.PairUrl(match.Value);phoneState="手機通道已建立，請用手機相機掃描 QR Code。";}UI(()=>{phoneStarting=false;phone.Enabled=true;phone.Text="4. 手機配對 QR Code";});}

 void StartServer(){
  bool started=false;
  for(int candidate=8765;candidate<=8785;candidate++){
   var listener=new TcpListener(IPAddress.Loopback,candidate);
   try{listener.Start();server=listener;localPort=candidate;started=true;break;}
   catch(SocketException ex){listener.Stop();if(ex.SocketErrorCode!=SocketError.AddressAlreadyInUse)throw;}
  }
  if(!started)throw new SocketException((int)SocketError.AddressAlreadyInUse);
var t=new Thread(()=>{while(!closing){try{using(var client=server.AcceptTcpClient()){client.ReceiveTimeout=2000;client.SendTimeout=2000;using(var stream=client.GetStream()){var reader=new StreamReader(stream,Encoding.ASCII,false,1024,true);string line=reader.ReadLine();int size=0;string h;while(!string.IsNullOrEmpty(h=reader.ReadLine())){size+=h.Length;if(size>8192)throw new IOException();}string body,kind,code;if(line=="GET /api/snapshot HTTP/1.1"){body=Snapshot();kind="application/json";code="200 OK";}else if(line!=null&&line.StartsWith("GET /api/history")&&line.EndsWith(" HTTP/1.1")){body=HistoryResponse(line.Split(' ')[1]);kind="application/json";code="200 OK";}else if(line=="GET /api/phone HTTP/1.1"){body=PhoneSnapshot();kind="application/json";code="200 OK";}else if(line=="GET /phone HTTP/1.1"){body=File.ReadAllText(Path.Combine("..","phone.html"),Encoding.UTF8);kind="text/html";code="200 OK";}else if(line=="GET /phone.js HTTP/1.1"||line=="GET /vendor/qrcode.js HTTP/1.1"){body=File.ReadAllText(Path.Combine("..",line.Split(' ')[1].Substring(1)),Encoding.UTF8);kind="text/javascript";code="200 OK";}else if(line=="GET /?mode=live HTTP/1.1"||line=="GET / HTTP/1.1"){body=File.ReadAllText(Path.Combine("..","index.html"),Encoding.UTF8).Replace("window.liveMode=new URLSearchParams(location.search).get(\"mode\")===\"live\";","window.liveMode=true;");kind="text/html";code="200 OK";}else if(line=="GET /large-order-alerts.js HTTP/1.1"||line=="GET /dashboard-live.js HTTP/1.1"||line=="GET /live-flow.js HTTP/1.1"||line=="GET /market-history.js HTTP/1.1"){string asset=line.Split(' ')[1].Substring(1);body=File.ReadAllText(Path.Combine("..",asset),Encoding.UTF8);kind="text/javascript";code="200 OK";}else{body="Not found";kind="text/plain";code="404 Not Found";}var bytes=Encoding.UTF8.GetBytes(body);var header=Encoding.ASCII.GetBytes("HTTP/1.1 "+code+"\r\nContent-Type: "+kind+"; charset=utf-8\r\nContent-Length: "+bytes.Length+"\r\nCache-Control: no-store\r\nConnection: close\r\nX-Content-Type-Options: nosniff\r\n\r\n");stream.Write(header,0,header.Length);stream.Write(bytes,0,bytes.Length);}}}catch(Exception){if(closing)break;}}});t.IsBackground=true;t.Start();}
}
