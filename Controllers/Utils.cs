using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.Linq;
using System.Net.Http.Headers;

namespace geoproxy.Controllers
{
    static class Utils
    {
        static object _lockObj = new object();
        static string _defaultStamp;

        public static void WriteLine(object arg)
        {
            WriteLine("{0}", arg);
        }

        public static void WriteLine(string format, params object[] args)
        {
            lock (_lockObj)
            {
                Trace.TraceError(String.Format(DateTime.UtcNow.ToString("s") + " " + format, args));
            }
        }

        public static string GetDefaultStamp()
        {
            if (_defaultStamp == null)
            {
                _defaultStamp = ConfigurationManager.AppSettings["WEBSITE_DEFAULT_STAMP"] ?? String.Empty;
            }

            return _defaultStamp;
        }

        public static string GetHeader(this HttpHeaders headers, string name)
        {
            IEnumerable<string> values;
            if (headers.TryGetValues(name, out values))
            {
                return values.FirstOrDefault();
            }
            return null;
        }
    }
}