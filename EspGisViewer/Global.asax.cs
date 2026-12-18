using System;
using System.Threading;
using System.Web;

namespace EspGisViewer
{
    public class Global : HttpApplication
    {
        protected void Application_Start(object sender, EventArgs e)
        {
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

            // SQLite calls block a thread-pool thread for the duration of each (disk-bound) query, and
            // map clients send tile requests in bursts. The pool otherwise adds threads beyond its
            // minimum at only ~1-2 per second, so raise the minimum to absorb bursts immediately.
            ThreadPool.GetMinThreads(out var workerThreads, out var ioThreads);
            var minimum = Environment.ProcessorCount * 4;
            ThreadPool.SetMinThreads(Math.Max(workerThreads, minimum), Math.Max(ioThreads, minimum));
            Console.WriteLine("EspGisViewer started");
        }
    }
}
