using WorkflowCore.Interface;
using WorkflowCore.Persistence.EntityFramework.Services;
using WorkflowCore.Persistence.SqlServer;
using WorkflowCore.UnitTests;
using Xunit;

namespace WorkflowCore.Tests.SqlServer
{
    [Collection("SqlServer collection")]
    public class LargeDataOptimizedPersistenceProviderFixture : BasePersistenceFixture
    {
        private readonly string _connectionString;

        public LargeDataOptimizedPersistenceProviderFixture(SqlDockerSetup setup)
        {
            _connectionString = SqlDockerSetup.OptimizedConnectionString;
        }

        protected override IPersistenceProvider Subject
        {
            get
            {
                var db = new LargeDataOptimizedEntityFrameworkPersistenceProvider(
                    new SqlContextFactory(_connectionString), true, true);
                db.EnsureStoreExists();
                return db;
            }
        }
    }
}
