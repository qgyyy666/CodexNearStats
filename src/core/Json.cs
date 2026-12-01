using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace DesktopMonitor
{
    internal static class Json
    {
        [ThreadStatic] private static JavaScriptSerializer decoder;
        internal static IDictionary<string,object> Parse(string line)
        {
            if(decoder==null) decoder=new JavaScriptSerializer {MaxJsonLength=8*1024*1024, RecursionLimit=112};
            return decoder.DeserializeObject(line) as IDictionary<string,object>;
        }
    }
}
