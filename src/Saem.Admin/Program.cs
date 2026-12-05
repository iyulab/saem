using Saem.Admin;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSaemAdmin(builder.Configuration);

var app = builder.Build();
app.MapSaemAdmin();
app.Run();
