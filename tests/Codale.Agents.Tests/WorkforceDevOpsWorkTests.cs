using Codale.Agents.Workforce;

namespace Codale.Agents.Tests;

public sealed class WorkforceDevOpsWorkTests
{
    [Theory]
    [InlineData("git commit -m \"Fix footer\"")]
    [InlineData("git add -A")]
    [InlineData("git push origin main")]
    [InlineData("git checkout -b feature")]
    [InlineData("git -C src merge dev")]
    [InlineData("dotnet build && git commit -am wip")]
    [InlineData("gh pr create --fill")]
    [InlineData("npm install")]
    [InlineData("npm i lodash")]
    [InlineData("cd web; pnpm add zod")]
    [InlineData("yarn add -D vitest")]
    [InlineData("npx prisma generate")]
    [InlineData("npx prisma migrate dev")]
    [InlineData("prisma db push")]
    [InlineData("pnpm prisma generate")]
    [InlineData("pip install requests")]
    [InlineData("dotnet add package Serilog")]
    [InlineData("dotnet add src/App.csproj package Serilog")]
    [InlineData("dotnet ef database update")]
    [InlineData("cargo add serde")]
    [InlineData("docker compose up -d")]
    [InlineData("kubectl apply -f deploy.yaml")]
    [InlineData("psql -c \"select 1\"")]
    [InlineData("winget install Git.Git")]
    [InlineData("Install-Module Az")]
    [InlineData("sudo apt-get install jq")]
    public void Source_control_packages_and_risky_operations_are_devops_work(string command) =>
        Assert.True(WorkforceDevOpsWork.IsDevOpsCommand(command));

    [Theory]
    [InlineData("git status")]
    [InlineData("git diff --stat")]
    [InlineData("git log --oneline -5")]
    [InlineData("git show HEAD")]
    [InlineData("git blame src/App.cs")]
    [InlineData("dotnet build")]
    [InlineData("dotnet test tests/App.Tests")]
    [InlineData("npm run build")]
    [InlineData("npm test")]
    [InlineData("pnpm run lint")]
    [InlineData("cat package.json")]
    [InlineData("echo \"git commit later\"")]
    [InlineData("rg prisma src")]
    [InlineData("")]
    [InlineData(null)]
    public void Reading_building_and_testing_stay_open_to_everyone(string? command) =>
        Assert.False(WorkforceDevOpsWork.IsDevOpsCommand(command));
}
