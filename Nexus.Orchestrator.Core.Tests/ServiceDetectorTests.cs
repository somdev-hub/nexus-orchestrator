using Nexus.Orchestrator.Core.Configuration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ServiceDetectorTests
{
    [Fact]
    public void Detects_a_maven_project_and_reads_its_name_and_spring_port()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("pom.xml", """
            <project>
              <artifactId>iam</artifactId>
              <name>IAM Service</name>
            </project>
            """);
        temp.CreateFile("src/main/resources/application.properties", """
            # server
            server.port=8080
            """);

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(DetectedServiceType.Backend, detection.Type);
        Assert.Equal("IAM Service", detection.SuggestedName);
        Assert.Equal("mvn", detection.StartCommand);
        Assert.Equal(new[] { "spring-boot:run" }, detection.StartArgs);
        Assert.Equal(8080, detection.Port);
        Assert.Equal("http://localhost:8080/actuator/health", detection.HealthUrl);
    }

    [Fact]
    public void Detects_a_vite_frontend_and_uses_the_port_from_the_dev_script()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("package.json", """
            {
              "name": "@nexus/suite",
              "scripts": { "dev": "vite --port 3003" },
              "devDependencies": { "vite": "^5.0.0" }
            }
            """);

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(DetectedServiceType.Frontend, detection.Type);
        Assert.Equal("suite", detection.SuggestedName);
        Assert.Equal("npm", detection.StartCommand);
        Assert.Equal(new[] { "run", "dev" }, detection.StartArgs);
        Assert.Equal(3003, detection.Port);
        Assert.Equal("http://localhost:3003/", detection.HealthUrl);
    }

    [Fact]
    public void Uses_framework_defaults_when_the_script_has_no_port()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("package.json", """
            {
              "name": "admin",
              "scripts": { "dev": "vite" },
              "devDependencies": { "vite": "^5.0.0" }
            }
            """);

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(5173, detection.Port);
    }

    [Fact]
    public void Detects_a_node_backend_from_its_dependencies()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("package.json", """
            {
              "name": "nexusbuddy",
              "scripts": { "start": "node server.js" },
              "dependencies": { "express": "^4.19.0" }
            }
            """);

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(DetectedServiceType.Backend, detection.Type);
        Assert.Equal(new[] { "start" }, detection.StartArgs);
    }

    [Fact]
    public void Detects_docker_compose_with_its_service_name_and_host_port()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("docker-compose.yml", """
            services:
              keycloak:
                image: quay.io/keycloak/keycloak:latest
                ports:
                  - "9090:8080"
            """);

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(DetectedServiceType.Docker, detection.Type);
        Assert.Equal("keycloak", detection.SuggestedName);
        Assert.Equal("docker", detection.StartCommand);
        Assert.Equal(new[] { "compose", "up", "-d" }, detection.StartArgs);
        Assert.Equal("docker", detection.StopCommand);
        Assert.Equal(new[] { "compose", "stop" }, detection.StopArgs);
        Assert.Equal(9090, detection.Port);
    }

    [Fact]
    public void Detects_a_lone_dockerfile_but_leaves_the_commands_to_the_user()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("Dockerfile", "FROM nginx:latest");

        var detection = Assert.IsType<ServiceDetection>(ServiceDetector.Detect(temp.Path));

        Assert.Equal(DetectedServiceType.Docker, detection.Type);
        Assert.Equal(string.Empty, detection.StartCommand);
        Assert.Equal("Dockerfile", detection.Evidence);
    }

    [Fact]
    public void Returns_null_for_folders_without_project_files()
    {
        using var temp = new TempDirectory();

        Assert.Null(ServiceDetector.Detect(temp.Path));
        Assert.Null(ServiceDetector.Detect(Path.Combine(temp.Path, "missing")));
    }
}
