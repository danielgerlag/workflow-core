using WorkflowCore.Interface;
using WorkflowCore.Persistence.EntityFramework.Services;
using WorkflowCore.Persistence.Sqlite;
using WorkflowCore.UnitTests;
using Xunit;

namespace WorkflowCore.Tests.Sqlite
{
    [Collection("Sqlite collection")]
    public class LargeDataOptimizedPersistenceProviderFixture : BasePersistenceFixture
    {
        private readonly string _connectionString;

        public LargeDataOptimizedPersistenceProviderFixture(SqliteSetup setup)
        {
            _connectionString = setup.ConnectionString;
        }

        protected override IPersistenceProvider Subject
        {
            get
            {
                var db = new LargeDataOptimizedEntityFrameworkPersistenceProvider(
                    new SqliteContextFactory(_connectionString), true, false);
                db.EnsureStoreExists();
                return db;
            }
        }
    }
}
