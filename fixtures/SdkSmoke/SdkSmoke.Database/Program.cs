using System;

using Assimalign.Cohesion;

const string sql = SqlFiles.Queries.FindUser;
const string oql = OqlFiles.Queries.FindUser;
const string gql = GqlFiles.Queries.FindUser;
Console.WriteLine($"Cohesion SDK smoke: Database:{typeof(AppEnvironment).FullName}:{sql.TrimEnd()}:{oql.TrimEnd()}:{gql.TrimEnd()}");
