using Koukan;
using Koukan.Fax;
using Koukan.Transcription;

// FAX を送るときに、PDFium を動かす子のプロセスとして自分を起こす (FaxRenderer)
if (args is [FaxRenderer.Command, var pdf, var tiff]) return FaxRenderer.RunChild(pdf, tiff);
// 留守電と FAX を文字にする子のプロセス (Transcriber)
if (args is [TranscribeProcess.Command, var kind, var file, var models]) return TranscribeProcess.RunChild(kind, file, models);

App.Build(Config.FromEnvironment()).Run();
return 0;
