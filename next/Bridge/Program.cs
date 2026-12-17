using System.Text;
using Nexus;

// One private pipe per window. No listener, web server or user data in command-line arguments.
Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
using var session = new DesktopSession();
while (Console.ReadLine() is { } request)
    Console.WriteLine(session.Dispatch(request));
