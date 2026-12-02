using System.Data;
using Microsoft.EntityFrameworkCore;

namespace CRS.Core.DataAccess;

public sealed class ADUsersDataAccess
{
    private readonly ADUsersContext _context;

    public ADUsersDataAccess(ADUsersContext context)
    {
        _context = context;
    }

    public async Task<bool> IsAdminAsync(
        Guid userId,
        string? adminValue,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty ||
            !Guid.TryParse(adminValue, out var adminId) ||
            adminId == Guid.Empty)
        {
            return false;
        }

        var connection = _context.Database.GetDbConnection();
        var closeConnection =
            connection.State != ConnectionState.Open;

        try
        {
            if (closeConnection)
            {
                await connection.OpenAsync(ct);
            }

            using var command = connection.CreateCommand();

            command.CommandText = "dbo.App_GetRolesForUser";
            command.CommandType = CommandType.StoredProcedure;
            command.CommandTimeout =
                _context.Database.GetCommandTimeout() ?? 30;

            var userParameter = command.CreateParameter();

            userParameter.ParameterName = "@UserID";
            userParameter.DbType = DbType.String;
            userParameter.Size = -1;
            userParameter.Value = userId.ToString("D");

            command.Parameters.Add(userParameter);

            await using var reader =
                await command.ExecuteReaderAsync(ct);

            while (await reader.ReadAsync(ct))
            {
                var returnedId = Convert.ToString(reader["ID"]);

                if (Guid.TryParse(returnedId, out var roleId) &&
                    roleId == adminId)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (closeConnection)
            {
                await connection.CloseAsync();
            }
        }
    }
}