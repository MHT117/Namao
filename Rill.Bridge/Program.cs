using Rill;

Reply response;
try
{
    Rill.Core.ReleaseTrust.VerifyLaunch();
    var input = await Protocol.ReadAsync<Handoff>(Console.OpenStandardInput());
    input.Validate();
    response = await Protocol.SendOrLaunchAsync(input);
}
catch (Exception e) { response = new Reply(false, e.Message); }
await Protocol.WriteAsync(Console.OpenStandardOutput(), response);
