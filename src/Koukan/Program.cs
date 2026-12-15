using Koukan;
using Koukan.Fax;

// FAX を送るときに、PDFium を動かす子のプロセスとして自分を起こす (FaxRenderer)
if (args is [FaxRenderer.Command, var pdf, var tiff]) return FaxRenderer.RunChild(pdf, tiff);

App.Build(Config.FromEnvironment()).Run();
return 0;
