using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

var cfg = app.Configuration.GetSection("Jwt");
var signingKey = cfg["SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey required.");
var issuer = cfg["Issuer"] ?? "platform-identity";
var audience = cfg["Audience"] ?? "platform-api";

// --- Seeded users (demo only). In reality this is your user store. Note that a
//     user belongs to exactly one tenant (bank) and the mapping is authoritative
//     here — so the tenant is baked into the token, not resolved per request. ---
var users = new Dictionary<string, (string Password, string Tenant, string[] Roles)>(StringComparer.OrdinalIgnoreCase)
{
    ["alice"] = ("pw", "bank-a", new[] { "teller" }),
    ["bob"]   = ("pw", "bank-a", new[] { "manager" }),
    ["dave"]  = ("pw", "bank-a", new[] { "auditor" }),
    ["carol"] = ("pw", "bank-b", new[] { "teller" }),
};

app.MapGet("/", () => "Identity & Tenant service. POST /token { username, password }");

app.MapPost("/token", (TokenRequest req) =>
{
    if (!users.TryGetValue(req.Username ?? "", out var u) || u.Password != req.Password)
        return Results.Unauthorized();

    var claims = new List<Claim>
    {
        new("sub", req.Username!),
        new("tenant_id", u.Tenant),   // <-- the signed tenant claim
    };
    claims.AddRange(u.Roles.Select(r => new Claim("role", r)));

    var creds = new SigningCredentials(
        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
        SecurityAlgorithms.HmacSha256);

    var token = new JwtSecurityToken(
        issuer: issuer,
        audience: audience,
        claims: claims,
        expires: DateTime.UtcNow.AddHours(1),
        signingCredentials: creds);

    return Results.Ok(new
    {
        access_token = new JwtSecurityTokenHandler().WriteToken(token),
        token_type = "Bearer",
        tenant = u.Tenant,
        roles = u.Roles,
    });
});

app.Run();

record TokenRequest(string? Username, string? Password);
