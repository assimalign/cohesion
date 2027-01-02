using System;

using Assimalign.Cohesion;

const string query = SqlFiles.Queries.FindUser;
Console.Write($"Cohesion SDK smoke: Database:{typeof(AppEnvironment).FullName}:{query}");
