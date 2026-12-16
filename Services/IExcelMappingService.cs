using UNVToUNXMigration.Models;

namespace UNVToUNXMigration.Services;

public interface IExcelMappingService
{
    List<DataSourceMapping> ReadMappings(string filePath);
}
