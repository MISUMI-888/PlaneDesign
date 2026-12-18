using System.Globalization;
using System.Text.Json;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Storage;
using PlaneDesign.Mcp.Protocol;
using PlaneDesign.Mcp.Tools;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class McpServerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _outsideDir;

    public McpServerTests()
    {
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignMcpTests",
            Guid.NewGuid().ToString("N"));
        _tempDir = Path.Combine(baseDir, "allowed");
        _outsideDir = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        var baseDir = Path.GetDirectoryName(_tempDir);
        try
        {
            if (baseDir is not null && Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
        catch
        {
            // テスト後始末のため失敗時は無視
        }
    }

    private McpStdioServer CreateServer()
    {
        var registry = new McpToolRegistry(_tempDir);
        return new McpStdioServer(registry, "PlaneDesign.Mcp", "0.1.0");
    }

    #region 1. JSON-RPC 2.0 Stdio Handshake & Protocol Tests

    [Fact]
    public void Protocol_InitializeNotificationPingAndToolsList_ReturnExpectedPayloads()
    {
        var server = CreateServer();

        // initialize
        var initLine = server.HandleJsonLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");
        Assert.NotNull(initLine);
        using var initDoc = JsonDocument.Parse(initLine!);
        var initRoot = initDoc.RootElement;
        Assert.Equal("2.0", initRoot.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, initRoot.GetProperty("id").GetInt32());
        var initResult = initRoot.GetProperty("result");
        Assert.Equal("2024-11-05", initResult.GetProperty("protocolVersion").GetString());
        Assert.Equal(JsonValueKind.Object, initResult.GetProperty("capabilities").GetProperty("tools").ValueKind);
        Assert.Equal("PlaneDesign.Mcp", initResult.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("0.1.0", initResult.GetProperty("serverInfo").GetProperty("version").GetString());

        // notifications/initialized -> no output line
        var notifyLine = server.HandleJsonLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Null(notifyLine);

        // ping -> {}
        var pingLine = server.HandleJsonLine("""{"jsonrpc":"2.0","id":"ping-1","method":"ping"}""");
        Assert.NotNull(pingLine);
        using var pingDoc = JsonDocument.Parse(pingLine!);
        Assert.Equal("ping-1", pingDoc.RootElement.GetProperty("id").GetString());
        var pingResult = pingDoc.RootElement.GetProperty("result");
        Assert.Equal(JsonValueKind.Object, pingResult.ValueKind);
        Assert.Empty(pingResult.EnumerateObject().ToArray());

        // tools/list -> all 35 registered tools with non-empty description and inputSchema
        var listLine = server.HandleJsonLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.NotNull(listLine);
        using var listDoc = JsonDocument.Parse(listLine!);
        var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(JsonValueKind.Array, tools.ValueKind);
        Assert.Equal(35, tools.GetArrayLength());

        var toolNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString();
            var description = tool.GetProperty("description").GetString();
            var inputSchema = tool.GetProperty("inputSchema");

            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.False(string.IsNullOrWhiteSpace(description));
            Assert.Equal(JsonValueKind.Object, inputSchema.ValueKind);
            Assert.Equal("object", inputSchema.GetProperty("type").GetString());
            Assert.True(toolNames.Add(name!), $"Duplicate tool name '{name}' found.");
        }

        Assert.Contains("create_project", toolNames);
        Assert.Contains("apply_batch", toolNames);
        Assert.Contains("compute_aerodynamics", toolNames);
        Assert.Contains("compute_weight_and_cg", toolNames);
        Assert.Contains("export_xflr5_package", toolNames);
        Assert.Contains("export_flow5_design", toolNames);
        Assert.Contains("restore_history", toolNames);
        Assert.Contains("recover_history", toolNames);
    }

    [Fact]
    public void Protocol_InvalidRequestsAndNotificationWithId_ReturnJsonRpcErrors()
    {
        var server = CreateServer();

        // Missing 'jsonrpc' without id -> -32600
        var missingJsonRpcLine = server.HandleJsonLine("""{"method":"ping"}""");
        Assert.NotNull(missingJsonRpcLine);
        using (var doc = JsonDocument.Parse(missingJsonRpcLine!))
        {
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Missing 'method' without id -> -32600
        var missingMethodLine = server.HandleJsonLine("""{"jsonrpc":"2.0"}""");
        Assert.NotNull(missingMethodLine);
        using (var doc = JsonDocument.Parse(missingMethodLine!))
        {
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Notification with id -> -32600
        var notifWithIdLine = server.HandleJsonLine("""{"jsonrpc":"2.0","id":77,"method":"notifications/initialized"}""");
        Assert.NotNull(notifWithIdLine);
        using (var doc = JsonDocument.Parse(notifWithIdLine!))
        {
            Assert.Equal(77, doc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Primitive params on initialize / ping / tools/list / tools/call -> -32602
        foreach (var method in new[] { "initialize", "ping", "tools/list", "tools/call" })
        {
            var primitiveParamsLine = server.HandleJsonLine(
                $$$"""{"jsonrpc":"2.0","id":88,"method":"{{{method}}}","params":123}""");
            Assert.NotNull(primitiveParamsLine);
            using var doc = JsonDocument.Parse(primitiveParamsLine!);
            Assert.Equal(88, doc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public void Protocol_MalformedJsonUnknownMethodAndUnknownTool_ReturnExpectedErrors()
    {
        var server = CreateServer();

        // Malformed JSON -> -32700
        var parseErrLine = server.HandleJsonLine("{not valid json");
        Assert.NotNull(parseErrLine);
        using var parseErrDoc = JsonDocument.Parse(parseErrLine!);
        Assert.Equal(-32700, parseErrDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // Unknown method -> -32601
        var methodErrLine = server.HandleJsonLine("""{"jsonrpc":"2.0","id":10,"method":"nonexistent/method"}""");
        Assert.NotNull(methodErrLine);
        using var methodErrDoc = JsonDocument.Parse(methodErrLine!);
        Assert.Equal(10, methodErrDoc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32601, methodErrDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // Unknown tool -> isError: true with UNKNOWN_TOOL
        var (isError, payload) = CallToolRaw(server, 11, "does_not_exist", new { });
        Assert.True(isError);
        Assert.Equal("UNKNOWN_TOOL", payload.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task RunAsync_MultiLineStdioSession_ProcessesRequestsAndSkipsNotifications()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "session.pdes.json");

        var requests = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            "",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""",
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "create_project",
                    arguments = new { project_path = projectPath, name = "SessionPlane" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new
                {
                    name = "get_project_summary",
                    arguments = new { project_path = projectPath }
                }
            })
        ]);

        using var input = new StringReader(requests);
        using var output = new StringWriter();

        await server.RunAsync(input, output);

        var lines = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        // 4 responses (initialize, ping, create_project, get_project_summary); notification & blank line produce no output
        Assert.Equal(4, lines.Length);

        using var doc1 = JsonDocument.Parse(lines[0]);
        Assert.Equal(1, doc1.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("2024-11-05", doc1.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

        using var doc2 = JsonDocument.Parse(lines[1]);
        Assert.Equal(2, doc2.RootElement.GetProperty("id").GetInt32());

        using var doc3 = JsonDocument.Parse(lines[2]);
        Assert.Equal(3, doc3.RootElement.GetProperty("id").GetInt32());
        var createPayload = ExtractToolPayload(doc3.RootElement, out var createIsError);
        Assert.False(createIsError);
        Assert.Equal(1L, createPayload.GetProperty("revision").GetInt64());

        using var doc4 = JsonDocument.Parse(lines[3]);
        Assert.Equal(4, doc4.RootElement.GetProperty("id").GetInt32());
        var summaryPayload = ExtractToolPayload(doc4.RootElement, out var summaryIsError);
        Assert.False(summaryIsError);
        Assert.Equal("SessionPlane", summaryPayload.GetProperty("name").GetString());
        Assert.Equal(1L, summaryPayload.GetProperty("revision").GetInt64());
    }

    #endregion

    #region 2. End-to-End Aircraft Design Workflow via tools/call

    [Fact]
    public void EndToEndAircraftWorkflow_ThroughMcpToolsCall_SucceedsAndRestoresHistory()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "rc_glider.pdes.json");
        var fuselagePdfPath = Path.Combine(_tempDir, "exports", "fuselage_master.pdf");
        var airfoilPdfPath = Path.Combine(_tempDir, "exports", "airfoil_master.pdf");
        var xflr5Dir = Path.Combine(_tempDir, "exports", "xflr5");
        var flow5Dir = Path.Combine(_tempDir, "exports", "flow5");

        var nextId = 1;

        // 1. create_project -> revision == 1
        var createRes = CallToolSuccess(server, nextId++, "create_project", new
        {
            project_path = projectPath,
            name = "TestGlider",
            notes = "Initial baseline"
        });
        Assert.Equal(1L, createRes.GetProperty("revision").GetInt64());

        // 2. generate_naca4_airfoil ("2412" & "0008")
        var naca2412Res = CallToolSuccess(server, nextId++, "generate_naca4_airfoil", new
        {
            project_path = projectPath,
            code = "2412",
            points_per_surface = 40,
            closed_trailing_edge = true
        });
        var airfoil2412Id = naca2412Res.GetProperty("details").GetProperty("airfoilId").GetGuid();

        var naca0008Res = CallToolSuccess(server, nextId++, "generate_naca4_airfoil", new
        {
            project_path = projectPath,
            code = "0008",
            points_per_surface = 40,
            closed_trailing_edge = true
        });
        var airfoil0008Id = naca0008Res.GetProperty("details").GetProperty("airfoilId").GetGuid();

        // 3. add_part (fuselage, main_wing, h_tail, v_tail, custom closed-loop part)
        var fuselageId = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "fuselage",
            name = "Fuselage",
            origin = new[] { 0.0, 0.0, 0.0 },
            symmetry = true
        }).GetProperty("details").GetProperty("partId").GetGuid();

        var mainWingId = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "main_wing",
            name = "MainWing",
            origin = new[] { 120.0, 0.0, 20.0 },
            symmetry = true
        }).GetProperty("details").GetProperty("partId").GetGuid();

        var hTailId = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "h_tail",
            name = "HTail",
            origin = new[] { 460.0, 0.0, 10.0 },
            symmetry = true
        }).GetProperty("details").GetProperty("partId").GetGuid();

        var vTailId = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "v_tail",
            name = "VTail",
            origin = new[] { 470.0, 0.0, 18.0 },
            symmetry = false
        }).GetProperty("details").GetProperty("partId").GetGuid();

        var customPartId = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "custom",
            name = "WingMountPlate",
            plane = "TopXY",
            require_closed_loop = false
        }).GetProperty("details").GetProperty("partId").GetGuid();

        // 4. set_fuselage_stations, set_hollow_zones, set_fillet_config, get_section_profile
        CallToolSuccess(server, nextId++, "set_fuselage_stations", new
        {
            project_path = projectPath,
            part_id = fuselageId,
            stations = new object[]
            {
                new { x_mm = 0.0, preset = "ellipse", width_mm = 28.0, top_height_mm = 16.0, bottom_height_mm = 14.0, interpolation = "linear" },
                new { x_mm = 150.0, preset = "rounded_rectangle", width_mm = 50.0, top_height_mm = 28.0, bottom_height_mm = 24.0, corner_radius_mm = 5.0, interpolation = "hermite" },
                new { x_mm = 320.0, preset = "rounded_rectangle", width_mm = 42.0, top_height_mm = 22.0, bottom_height_mm = 20.0, corner_radius_mm = 4.0, interpolation = "linear" },
                new { x_mm = 540.0, preset = "ellipse", width_mm = 16.0, top_height_mm = 10.0, bottom_height_mm = 10.0, interpolation = "linear" }
            }
        });

        CallToolSuccess(server, nextId++, "set_hollow_zones", new
        {
            project_path = projectPath,
            part_id = fuselageId,
            hollow_zones = new object[]
            {
                new
                {
                    x_start_mm = 80.0,
                    x_end_mm = 280.0,
                    wall_thickness_mm = 6.0,
                    min_inner_radius_mm = 2.0,
                    min_remaining_thickness_mm = 1.0,
                    has_front_bulkhead = true,
                    has_rear_bulkhead = true
                }
            }
        });

        CallToolSuccess(server, nextId++, "set_fillet_config", new
        {
            project_path = projectPath,
            part_id = fuselageId,
            extension_tab_width_mm = 8.0,
            extension_tab_length_mm = 8.0,
            outer_tab_corner_radius_mm = 2.0
        });

        var profileRes = CallToolSuccess(server, nextId++, "get_section_profile", new
        {
            project_path = projectPath,
            part_id = fuselageId,
            x_mm = 180.0,
            sample_count = 64
        });
        var profile = profileRes.GetProperty("profile");
        Assert.True(profile.GetProperty("isHollow").GetBoolean());
        Assert.True(profile.GetProperty("outerAreaMm2").GetDouble() > 0.0);
        Assert.True(profile.GetProperty("innerAreaMm2").GetDouble() > 0.0);

        // 5. set_wing_analysis_params & assign_airfoil
        CallToolSuccess(server, nextId++, "set_wing_analysis_params", new
        {
            project_path = projectPath,
            part_id = mainWingId,
            span_edit_mode = "ProjectedSpan",
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 190.0, x_offset_mm = 0.0, dihedral_deg = 4.0, incidence_deg = 2.0, washout_deg = 0.0, chord_panels = 13, span_panels = 10 },
                new { span_position_mm = 260.0, chord_mm = 160.0, x_offset_mm = 10.0, dihedral_deg = 4.0, incidence_deg = 2.0, washout_deg = 0.5, chord_panels = 13, span_panels = 10 },
                new { span_position_mm = 500.0, chord_mm = 110.0, x_offset_mm = 30.0, dihedral_deg = 4.0, incidence_deg = 2.0, washout_deg = 1.5, chord_panels = 13, span_panels = 10 }
            }
        });
        CallToolSuccess(server, nextId++, "assign_airfoil", new
        {
            project_path = projectPath,
            part_id = mainWingId,
            airfoil_id = airfoil2412Id
        });

        CallToolSuccess(server, nextId++, "set_wing_analysis_params", new
        {
            project_path = projectPath,
            part_id = hTailId,
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 90.0, x_offset_mm = 0.0, incidence_deg = -1.0 },
                new { span_position_mm = 160.0, chord_mm = 65.0, x_offset_mm = 12.0, incidence_deg = -1.0 }
            }
        });
        CallToolSuccess(server, nextId++, "assign_airfoil", new
        {
            project_path = projectPath,
            part_id = hTailId,
            airfoil_id = airfoil0008Id
        });

        CallToolSuccess(server, nextId++, "set_wing_analysis_params", new
        {
            project_path = projectPath,
            part_id = vTailId,
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 95.0, x_offset_mm = 0.0 },
                new { span_position_mm = 120.0, chord_mm = 60.0, x_offset_mm = 20.0 }
            }
        });
        CallToolSuccess(server, nextId++, "assign_airfoil", new
        {
            project_path = projectPath,
            part_id = vTailId,
            airfoil_id = airfoil0008Id
        });

        CallToolSuccess(server, nextId++, "set_fillet_config", new
        {
            project_path = projectPath,
            part_id = mainWingId,
            enabled = true,
            fillet_radius_mm = 5.0,
            block_count = 2
        });

        // 6. set_aero_environment, set_weight_items, set_polar_re_range, set_aero_edge_mapping
        CallToolSuccess(server, nextId++, "set_aero_environment", new
        {
            project_path = projectPath,
            temperature_c = 20.0,
            pressure_hpa = 1013.25
        });

        CallToolSuccess(server, nextId++, "set_weight_items", new
        {
            project_path = projectPath,
            foam_density_g_per_cm3 = 0.032,
            is_multi_engine = false,
            is_autonomous = false,
            custom_items = new object[]
            {
                new { name = "Battery", category = "Power", mass_grams = 55.0, quantity = 1, cg = new[] { 95.0, 0.0, 0.0 } },
                new { name = "Motor", category = "Propulsion", mass_grams = 28.0, quantity = 1, cg = new[] { 20.0, 0.0, 0.0 } },
                new { name = "WingSpar", category = "Structure", mass_grams = 18.0, quantity = 2, cg = new[] { 170.0, 140.0, 20.0 } }
            }
        });

        CallToolSuccess(server, nextId++, "set_polar_re_range", new
        {
            project_path = projectPath,
            re_min = 40000.0,
            re_max = 100000.0,
            re_step = 20000.0
        });

        CallToolSuccess(server, nextId++, "set_aero_edge_mapping", new
        {
            project_path = projectPath,
            main_wing_id = mainWingId,
            h_tail_id = hTailId,
            v_tail_id = vTailId,
            fuselage_id = fuselageId
        });

        // 7. add_segment / move_control_point / join_endpoints / validate_closed_loops
        var seg1Id = CallToolSuccess(server, nextId++, "add_segment", new
        {
            project_path = projectPath,
            part_id = customPartId,
            segment_type = "line",
            start_x = 0.0,
            start_y = 0.0,
            end_x = 40.0,
            end_y = 0.0
        }).GetProperty("details").GetProperty("segmentId").GetGuid();

        var seg2Id = CallToolSuccess(server, nextId++, "add_segment", new
        {
            project_path = projectPath,
            part_id = customPartId,
            segment_type = "line",
            start_x = 40.0,
            start_y = 0.0,
            end_x = 25.0,
            end_y = 25.0
        }).GetProperty("details").GetProperty("segmentId").GetGuid();

        var seg3Id = CallToolSuccess(server, nextId++, "add_segment", new
        {
            project_path = projectPath,
            part_id = customPartId,
            segment_type = "line",
            start_x = 25.0,
            start_y = 25.0,
            end_x = 2.0,
            end_y = 2.0
        }).GetProperty("details").GetProperty("segmentId").GetGuid();

        // Move seg2 end & seg3 start slightly, then join seg3 end to seg1 start to close the loop
        CallToolSuccess(server, nextId++, "move_control_point", new
        {
            project_path = projectPath,
            part_id = customPartId,
            segment_id = seg2Id,
            point_role = "end",
            x = 20.0,
            y = 30.0
        });
        CallToolSuccess(server, nextId++, "move_control_point", new
        {
            project_path = projectPath,
            part_id = customPartId,
            segment_id = seg3Id,
            point_role = "start",
            x = 20.0,
            y = 30.0
        });

        CallToolSuccess(server, nextId++, "join_endpoints", new
        {
            project_path = projectPath,
            part_id = customPartId,
            first_segment_id = seg3Id,
            first_is_start = false,
            second_segment_id = seg1Id,
            second_is_start = true,
            target_x = 0.0,
            target_y = 0.0
        });

        var loopValidation = CallToolSuccess(server, nextId++, "validate_closed_loops", new
        {
            project_path = projectPath,
            part_id = customPartId,
            require_single_loop = true
        });
        Assert.True(loopValidation.GetProperty("isClosed").GetBoolean());
        Assert.Equal(1, loopValidation.GetProperty("loopCount").GetInt32());
        Assert.Equal(3, loopValidation.GetProperty("segmentCount").GetInt32());

        // Capture checkpoint before a final distinguishing modification for restore_history check
        var checkpointSummary = CallToolSuccess(server, nextId++, "get_project_summary", new
        {
            project_path = projectPath
        });
        var checkpointRevision = checkpointSummary.GetProperty("revision").GetInt64();
        var checkpointPartCount = checkpointSummary.GetProperty("partCount").GetInt32();

        // 8. compute_aerodynamics & compute_weight_and_cg
        var aeroRes = CallToolSuccess(server, nextId++, "compute_aerodynamics", new
        {
            project_path = projectPath
        });
        var summary = aeroRes.GetProperty("summary");
        var exact = summary.GetProperty("exact");
        var compat = summary.GetProperty("compat");
        Assert.True(exact.GetProperty("totalWingAreaM2").GetDouble() > 0.0);
        Assert.True(compat.GetProperty("exposedWingAreaM2").GetDouble() > 0.0);
        Assert.True(exact.GetProperty("representativeRe").GetDouble() > 0.0);
        Assert.True(compat.GetProperty("representativeRe").GetDouble() > 0.0);

        var weightRes = CallToolSuccess(server, nextId++, "compute_weight_and_cg", new
        {
            project_path = projectPath
        });
        var weightResult = weightRes.GetProperty("result");
        Assert.True(weightResult.GetProperty("totalMassGrams").GetDouble() > 0.0);
        Assert.True(weightResult.GetProperty("si").GetProperty("totalMassKg").GetDouble() > 0.0);
        Assert.True(double.IsFinite(weightResult.GetProperty("centerOfGravityMm").GetProperty("x").GetDouble()));
        Assert.True(weightResult.GetProperty("inertiaMm2G").GetProperty("ixx").GetDouble() > 0.0);
        Assert.True(weightResult.GetProperty("si").GetProperty("ixxKgM2").GetDouble() > 0.0);

        // 9. preflight_aero_export -> canExport == true
        var preflightRes = CallToolSuccess(server, nextId++, "preflight_aero_export", new
        {
            project_path = projectPath,
            output_dir = xflr5Dir
        });
        Assert.True(preflightRes.GetProperty("canExport").GetBoolean());

        // 10. export_fuselage_master_pdf & export_airfoil_master_pdf
        var fuselagePdfRes = CallToolSuccess(server, nextId++, "export_fuselage_master_pdf", new
        {
            project_path = projectPath,
            part_id = fuselageId,
            output_path = fuselagePdfPath,
            x_positions_mm = new[] { 100.0, 200.0 }
        });
        Assert.True(File.Exists(fuselagePdfPath));
        Assert.True(fuselagePdfRes.GetProperty("byteCount").GetInt32() > 0);
        var fuselagePages = PdfStreamCoordinateExtractor.Extract(File.ReadAllBytes(fuselagePdfPath));
        Assert.NotEmpty(fuselagePages);
        Assert.True(fuselagePages[0].Segments.Count > 0);

        var airfoilPdfRes = CallToolSuccess(server, nextId++, "export_airfoil_master_pdf", new
        {
            project_path = projectPath,
            output_path = airfoilPdfPath,
            airfoil_id = airfoil2412Id,
            chord_mm = 180.0,
            effective_angle_deg = 2.0,
            copies = 1
        });
        Assert.True(airfoilPdfRes.GetProperty("exported").GetBoolean());
        Assert.True(File.Exists(airfoilPdfPath));
        var airfoilPages = PdfStreamCoordinateExtractor.Extract(File.ReadAllBytes(airfoilPdfPath));
        Assert.NotEmpty(airfoilPages);
        Assert.True(airfoilPages[0].Segments.Count > 0);

        // 11. export_xflr5_package & export_flow5_design
        var xflr5Res = CallToolSuccess(server, nextId++, "export_xflr5_package", new
        {
            project_path = projectPath,
            output_dir = xflr5Dir,
            include_body = true
        });
        Assert.True(File.Exists(Path.Combine(xflr5Dir, "plane.xml")));
        Assert.True(File.Exists(Path.Combine(xflr5Dir, "polar_T1.xml")));
        Assert.True(File.Exists(Path.Combine(xflr5Dir, "polar_T2.xml")));
        Assert.True(File.Exists(Path.Combine(xflr5Dir, "polar_T7.xml")));
        Assert.True(xflr5Res.GetProperty("airfoilDatPaths").GetArrayLength() >= 2);
        foreach (var datPath in xflr5Res.GetProperty("airfoilDatPaths").EnumerateArray())
        {
            Assert.True(File.Exists(datPath.GetString()!));
        }

        var flow5Res = CallToolSuccess(server, nextId++, "export_flow5_design", new
        {
            project_path = projectPath,
            output_dir = flow5Dir
        });
        Assert.True(File.Exists(Path.Combine(flow5Dir, "design.yaml")));
        Assert.True(flow5Res.GetProperty("airfoilDatPaths").GetArrayLength() >= 2);
        foreach (var datPath in flow5Res.GetProperty("airfoilDatPaths").EnumerateArray())
        {
            Assert.True(File.Exists(datPath.GetString()!));
        }

        // 12. Mutate once more, then list_history & restore_history
        var extraAddRes = CallToolSuccess(server, nextId++, "add_part", new
        {
            project_path = projectPath,
            kind = "custom",
            name = "ExtraPartToBeRolledBack"
        });
        var revisionBeforeRestore = extraAddRes.GetProperty("revision").GetInt64();
        Assert.Equal(checkpointRevision + 1, revisionBeforeRestore);

        var historyRes = CallToolSuccess(server, nextId++, "list_history", new
        {
            project_path = projectPath
        });
        var entries = historyRes.GetProperty("entries");
        Assert.True(entries.GetArrayLength() >= 2);

        string? checkpointEntryId = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.GetProperty("revision").GetInt64() == checkpointRevision)
            {
                checkpointEntryId = entry.GetProperty("entryId").GetString();
                break;
            }
        }
        Assert.False(string.IsNullOrWhiteSpace(checkpointEntryId));

        var restoreRes = CallToolSuccess(server, nextId++, "restore_history", new
        {
            project_path = projectPath,
            entry_id = checkpointEntryId
        });
        var restoredRevision = restoreRes.GetProperty("revision").GetInt64();
        Assert.Equal(revisionBeforeRestore + 1, restoredRevision);

        var postRestoreSummary = CallToolSuccess(server, nextId++, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(restoredRevision, postRestoreSummary.GetProperty("revision").GetInt64());
        Assert.Equal(checkpointPartCount, postRestoreSummary.GetProperty("partCount").GetInt32());
        var restoredPartNames = postRestoreSummary.GetProperty("parts")
            .EnumerateArray()
            .Select(static p => p.GetProperty("name").GetString())
            .ToArray();
        Assert.DoesNotContain("ExtraPartToBeRolledBack", restoredPartNames);
    }

    #endregion

    #region 3. apply_batch Atomicity & Rollback Tests

    [Fact]
    public void ApplyBatch_CrossHandlerSuccess_IncrementsRevisionByOneAndCreatesOneHistoryEntry()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "batch_success.pdes.json");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "BatchSuccessPlane"
        });

        var initialHistoryCount = CallToolSuccess(server, 2, "list_history", new
        {
            project_path = projectPath
        }).GetProperty("count").GetInt32();

        var batchRes = CallToolSuccess(server, 3, "apply_batch", new
        {
            project_path = projectPath,
            expected_revision = 1,
            operations = new object[]
            {
                new
                {
                    tool = "add_part",
                    arguments = new { kind = "main_wing", name = "BatchWing", origin = new[] { 100.0, 0.0, 10.0 } }
                },
                new
                {
                    tool = "set_aero_environment",
                    arguments = new { temperature_c = 25.0, pressure_hpa = 1005.0 }
                },
                new
                {
                    tool = "set_weight_items",
                    arguments = new
                    {
                        foam_density_g_per_cm3 = 0.035,
                        custom_items = new object[]
                        {
                            new { name = "Rx", category = "Avionics", mass_grams = 12.0, quantity = 1, cg = new[] { 80.0, 0.0, 0.0 } }
                        }
                    }
                }
            }
        });

        Assert.Equal(2L, batchRes.GetProperty("revision").GetInt64());
        var details = batchRes.GetProperty("details");
        Assert.Equal(3, details.GetProperty("operationCount").GetInt32());

        var afterHistoryCount = CallToolSuccess(server, 4, "list_history", new
        {
            project_path = projectPath
        }).GetProperty("count").GetInt32();
        Assert.Equal(initialHistoryCount + 1, afterHistoryCount);

        var summary = CallToolSuccess(server, 5, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(2L, summary.GetProperty("revision").GetInt64());
        Assert.Equal(1, summary.GetProperty("partCount").GetInt32());
        Assert.Equal(25.0, summary.GetProperty("aeroSettings").GetProperty("temperatureC").GetDouble(), precision: 6);
        Assert.Equal(0.035, summary.GetProperty("weightSettings").GetProperty("foamDensityGPerCm3").GetDouble(), precision: 6);
    }

    [Fact]
    public void ApplyBatch_FailureOnSecondStep_RollsBackAllChangesAndLeavesDiskUnchanged()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "batch_rollback.pdes.json");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "BatchRollbackPlane"
        });

        var diskBefore = File.ReadAllText(projectPath);
        var historyBefore = CallToolSuccess(server, 2, "list_history", new
        {
            project_path = projectPath
        }).GetProperty("count").GetInt32();

        var (isError, payload) = CallToolRaw(server, 3, "apply_batch", new
        {
            project_path = projectPath,
            expected_revision = 1,
            operations = new object[]
            {
                new
                {
                    tool = "add_part",
                    arguments = new { kind = "main_wing", name = "ShouldBeRolledBack" }
                },
                new
                {
                    tool = "set_aero_environment",
                    arguments = new { temperature_c = 20.0, pressure_hpa = -500.0 }
                }
            }
        });

        Assert.True(isError);
        Assert.Equal("BATCH_ROLLED_BACK", payload.GetProperty("errorCode").GetString());
        Assert.Equal(1, payload.GetProperty("failedStepIndex").GetInt32());

        var diskAfter = File.ReadAllText(projectPath);
        Assert.Equal(diskBefore, diskAfter);

        var summary = CallToolSuccess(server, 4, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(1L, summary.GetProperty("revision").GetInt64());
        Assert.Equal(0, summary.GetProperty("partCount").GetInt32());

        var historyAfter = CallToolSuccess(server, 5, "list_history", new
        {
            project_path = projectPath
        }).GetProperty("count").GetInt32();
        Assert.Equal(historyBefore, historyAfter);
    }

    #endregion

    #region 4. Optimistic Lock Conflict & Path Security Tests

    [Fact]
    public void OptimisticLock_StaleExpectedRevision_ReturnsRevisionConflictWithCurrentRevision()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "conflict.pdes.json");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "ConflictPlane"
        });
        var rev2 = CallToolSuccess(server, 2, "add_part", new
        {
            project_path = projectPath,
            expected_revision = 1,
            kind = "fuselage",
            name = "Fuselage"
        });
        Assert.Equal(2L, rev2.GetProperty("revision").GetInt64());

        var (isError, payload) = CallToolRaw(server, 3, "add_part", new
        {
            project_path = projectPath,
            expected_revision = 1,
            kind = "main_wing",
            name = "StaleWing"
        });

        Assert.True(isError);
        Assert.Equal("REVISION_CONFLICT", payload.GetProperty("errorCode").GetString());
        Assert.Equal(1L, payload.GetProperty("expectedRevision").GetInt64());
        Assert.Equal(2L, payload.GetProperty("currentRevision").GetInt64());

        // Confirm disk state was not modified by the rejected write
        var summary = CallToolSuccess(server, 4, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(2L, summary.GetProperty("revision").GetInt64());
        Assert.Equal(1, summary.GetProperty("partCount").GetInt32());
    }

    [Fact]
    public void PathSecurity_TraversalOutsideAllowedRoot_ReturnsPathAccessDenied()
    {
        var server = CreateServer();
        var validProjectPath = Path.Combine(_tempDir, "valid_security.pdes.json");

        // Setup valid project with fuselage, wing, and airfoil for export path checks
        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = validProjectPath,
            name = "SecurityPlane"
        });
        var foilId = CallToolSuccess(server, 2, "generate_naca4_airfoil", new
        {
            project_path = validProjectPath,
            code = "2412"
        }).GetProperty("details").GetProperty("airfoilId").GetGuid();
        var wingId = CallToolSuccess(server, 3, "add_part", new
        {
            project_path = validProjectPath,
            kind = "main_wing",
            name = "Wing"
        }).GetProperty("details").GetProperty("partId").GetGuid();
        CallToolSuccess(server, 4, "set_wing_analysis_params", new
        {
            project_path = validProjectPath,
            part_id = wingId,
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 160.0, x_offset_mm = 0.0, airfoil_id = foilId },
                new { span_position_mm = 400.0, chord_mm = 110.0, x_offset_mm = 20.0, airfoil_id = foilId }
            }
        });

        // 1. Traversal via project_path (relative .. escaping allowedRoot)
        var escapedProjectRel = Path.Combine(_tempDir, "..", "outside", "escape.pdes.json");
        var (projIsError, projPayload) = CallToolRaw(server, 5, "create_project", new
        {
            project_path = escapedProjectRel,
            name = "Escaped"
        });
        Assert.True(projIsError);
        Assert.Equal("PATH_ACCESS_DENIED", projPayload.GetProperty("errorCode").GetString());

        // 2. Traversal via project_path (direct outside path)
        var outsideProjectAbs = Path.Combine(_outsideDir, "outside.pdes.json");
        var (readIsError, readPayload) = CallToolRaw(server, 6, "get_project_summary", new
        {
            project_path = outsideProjectAbs
        });
        Assert.True(readIsError);
        Assert.Equal("PATH_ACCESS_DENIED", readPayload.GetProperty("errorCode").GetString());

        // 3. Traversal via output_path (export_airfoil_master_pdf)
        var outsidePdfPath = Path.Combine(_outsideDir, "escape.pdf");
        var (pdfIsError, pdfPayload) = CallToolRaw(server, 7, "export_airfoil_master_pdf", new
        {
            project_path = validProjectPath,
            output_path = outsidePdfPath,
            airfoil_id = foilId,
            chord_mm = 160.0
        });
        Assert.True(pdfIsError);
        Assert.Equal("PATH_ACCESS_DENIED", pdfPayload.GetProperty("errorCode").GetString());
        Assert.False(File.Exists(outsidePdfPath));

        // 4. Traversal via output_dir (export_xflr5_package & export_flow5_design & preflight_aero_export)
        var escapedOutputDir = Path.Combine(_tempDir, "..", "outside", "xflr5_escape");
        var (xflr5IsError, xflr5Payload) = CallToolRaw(server, 8, "export_xflr5_package", new
        {
            project_path = validProjectPath,
            output_dir = escapedOutputDir
        });
        Assert.True(xflr5IsError);
        Assert.Equal("PATH_ACCESS_DENIED", xflr5Payload.GetProperty("errorCode").GetString());

        var (flow5IsError, flow5Payload) = CallToolRaw(server, 9, "export_flow5_design", new
        {
            project_path = validProjectPath,
            output_dir = _outsideDir
        });
        Assert.True(flow5IsError);
        Assert.Equal("PATH_ACCESS_DENIED", flow5Payload.GetProperty("errorCode").GetString());

        var (preflightIsError, preflightPayload) = CallToolRaw(server, 10, "preflight_aero_export", new
        {
            project_path = validProjectPath,
            output_dir = _outsideDir
        });
        Assert.True(preflightIsError);
        Assert.Equal("PATH_ACCESS_DENIED", preflightPayload.GetProperty("errorCode").GetString());
    }

    #endregion

    #region 5. Regression Tests (Preflight Abort, Typed Aero Metadata, History Recovery, Batch & Symlink Security)

    [Fact]
    public void Export_PreflightError_AbortsExportWithPreflightFailed()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "non_ascii_preflight.pdes.json");
        var xflr5Out = Path.Combine(_tempDir, "preflight_xflr5_out");
        var flow5Out = Path.Combine(_tempDir, "preflight_flow5_out");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "ValidAsciiProject"
        });
        var foilId = CallToolSuccess(server, 2, "generate_naca4_airfoil", new
        {
            project_path = projectPath,
            code = "2412",
            name = "非ASCII翼型"
        }).GetProperty("details").GetProperty("airfoilId").GetGuid();
        var wingId = CallToolSuccess(server, 3, "add_part", new
        {
            project_path = projectPath,
            kind = "main_wing",
            name = "主翼"
        }).GetProperty("details").GetProperty("partId").GetGuid();
        CallToolSuccess(server, 4, "set_wing_analysis_params", new
        {
            project_path = projectPath,
            part_id = wingId,
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 160.0, x_offset_mm = 0.0, airfoil_id = foilId },
                new { span_position_mm = 400.0, chord_mm = 110.0, x_offset_mm = 20.0, airfoil_id = foilId }
            }
        });

        var (xflr5IsError, xflr5Payload) = CallToolRaw(server, 5, "export_xflr5_package", new
        {
            project_path = projectPath,
            output_dir = xflr5Out
        });
        Assert.True(xflr5IsError);
        Assert.Equal("PREFLIGHT_FAILED", xflr5Payload.GetProperty("errorCode").GetString());
        Assert.False(xflr5Payload.GetProperty("preflight").GetProperty("canExport").GetBoolean());
        Assert.False(Directory.Exists(xflr5Out));

        var (flow5IsError, flow5Payload) = CallToolRaw(server, 6, "export_flow5_design", new
        {
            project_path = projectPath,
            output_dir = flow5Out
        });
        Assert.True(flow5IsError);
        Assert.Equal("PREFLIGHT_FAILED", flow5Payload.GetProperty("errorCode").GetString());
        Assert.False(flow5Payload.GetProperty("preflight").GetProperty("canExport").GetBoolean());
        Assert.False(Directory.Exists(flow5Out));
    }

    [Fact]
    public void AeroSettings_DoNotPolluteNotes_AndPersistInTypedFields()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "typed_aero_fields.pdes.json");
        const string originalNotes = "User design notes: must remain completely untouched.";

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "TypedAeroPlane",
            notes = originalNotes
        });

        var wingId = CallToolSuccess(server, 2, "add_part", new
        {
            project_path = projectPath,
            kind = "main_wing",
            name = "MainWing"
        }).GetProperty("details").GetProperty("partId").GetGuid();

        var hTailId = CallToolSuccess(server, 3, "add_part", new
        {
            project_path = projectPath,
            kind = "h_tail",
            name = "HTail"
        }).GetProperty("details").GetProperty("partId").GetGuid();

        CallToolSuccess(server, 4, "set_aero_edge_mapping", new
        {
            project_path = projectPath,
            main_wing_id = wingId,
            h_tail_id = hTailId,
            h_tail_moment_arm_override_mm = 345.5,
            edge_mapping = new Dictionary<string, string> { ["MainWing"] = "WingTop" }
        });

        CallToolSuccess(server, 5, "set_polar_re_range", new
        {
            project_path = projectPath,
            re_list = new[] { 40000.0, 60000.0, 80000.0 }
        });

        var summary = CallToolSuccess(server, 6, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(originalNotes, summary.GetProperty("notes").GetString());

        var repo = new ProjectRepository(_tempDir);
        var loaded = repo.Load(projectPath).Project;
        Assert.Equal(originalNotes, loaded.Notes);
        Assert.NotNull(loaded.AeroEdgeMapping);
        Assert.Equal(wingId, loaded.AeroEdgeMapping!.MainWingId);
        Assert.Equal(hTailId, loaded.AeroEdgeMapping.HTailId);
        Assert.Equal(345.5, loaded.AeroEdgeMapping.HTailMomentArmOverrideMm);
        Assert.Equal([40000.0, 60000.0, 80000.0], loaded.PolarReynolds);
    }

    [Fact]
    public void RecoverHistory_RecoversDeletedOrCorruptedProject()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "recover_target.pdes.json");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "RecoverablePlane"
        });
        CallToolSuccess(server, 2, "add_part", new
        {
            project_path = projectPath,
            kind = "main_wing",
            name = "WingOne"
        });
        var rev3Res = CallToolSuccess(server, 3, "add_part", new
        {
            project_path = projectPath,
            kind = "h_tail",
            name = "TailTwo"
        });
        var projectId = rev3Res.GetProperty("projectId").GetGuid();
        Assert.Equal(3L, rev3Res.GetProperty("revision").GetInt64());

        // Case A: Main project file deleted
        File.Delete(projectPath);
        Assert.False(File.Exists(projectPath));

        var listDeleted = CallToolSuccess(server, 4, "recover_history", new
        {
            project_path = projectPath
        });
        Assert.Equal("list", listDeleted.GetProperty("mode").GetString());
        Assert.Equal(1, listDeleted.GetProperty("projectCount").GetInt32());
        var entries = listDeleted.GetProperty("projects")[0].GetProperty("entries");
        var rev3EntryId = entries.EnumerateArray()
            .First(static e => e.GetProperty("revision").GetInt64() == 3L)
            .GetProperty("entryId")
            .GetString()!;

        var recoveredDeleted = CallToolSuccess(server, 5, "recover_history", new
        {
            project_path = projectPath,
            project_id = projectId,
            entry_id = rev3EntryId
        });
        Assert.Equal("recovered", recoveredDeleted.GetProperty("mode").GetString());
        Assert.Equal(4L, recoveredDeleted.GetProperty("revision").GetInt64());
        Assert.True(File.Exists(projectPath));

        var summaryAfterDeleteRecovery = CallToolSuccess(server, 6, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(4L, summaryAfterDeleteRecovery.GetProperty("revision").GetInt64());
        Assert.Equal(2, summaryAfterDeleteRecovery.GetProperty("partCount").GetInt32());

        // Case B: Main project file corrupted
        File.WriteAllText(projectPath, "{ invalid json content !!!");

        var listCorrupted = CallToolSuccess(server, 7, "recover_history", new
        {
            project_path = projectPath
        });
        Assert.Equal("list", listCorrupted.GetProperty("mode").GetString());
        var corruptedEntries = listCorrupted.GetProperty("projects")[0].GetProperty("entries");
        var rev4EntryId = corruptedEntries.EnumerateArray()
            .First(static e => e.GetProperty("revision").GetInt64() == 4L)
            .GetProperty("entryId")
            .GetString()!;

        var recoveredCorrupted = CallToolSuccess(server, 8, "recover_history", new
        {
            project_path = projectPath,
            entry_id = rev4EntryId
        });
        Assert.Equal("recovered", recoveredCorrupted.GetProperty("mode").GetString());
        Assert.Equal(5L, recoveredCorrupted.GetProperty("revision").GetInt64());

        var summaryAfterCorruptRecovery = CallToolSuccess(server, 9, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(5L, summaryAfterCorruptRecovery.GetProperty("revision").GetInt64());
        Assert.Equal(2, summaryAfterCorruptRecovery.GetProperty("partCount").GetInt32());
    }

    [Fact]
    public void ApplyBatch_PathAccessDeniedInStep_SurfacesPathAccessDenied_AndCommitValidationFailureRollsBack()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "batch_edge_cases.pdes.json");
        var outsideDatPath = Path.Combine(_outsideDir, "outside.dat");
        File.WriteAllText(outsideDatPath, "OUTSIDE\n1.0 0.0\n0.0 0.0\n1.0 0.0\n");

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "BatchEdgePlane"
        });
        var diskSnapshot = File.ReadAllText(projectPath);

        // 1. Path traversal inside a batch step must surface PATH_ACCESS_DENIED (not BATCH_ROLLED_BACK)
        var (pathIsError, pathPayload) = CallToolRaw(server, 2, "apply_batch", new
        {
            project_path = projectPath,
            expected_revision = 1,
            operations = new object[]
            {
                new
                {
                    tool = "add_part",
                    arguments = new { kind = "fuselage", name = "ShouldNotPersist" }
                },
                new
                {
                    tool = "import_airfoil",
                    arguments = new { source_path = outsideDatPath }
                }
            }
        });
        Assert.True(pathIsError);
        Assert.Equal("PATH_ACCESS_DENIED", pathPayload.GetProperty("errorCode").GetString());
        Assert.Equal(diskSnapshot, File.ReadAllText(projectPath));

        // 2. Custom part with require_closed_loop=true and no segments fails on commit validation -> failedStepIndex == -1
        var (commitIsError, commitPayload) = CallToolRaw(server, 3, "apply_batch", new
        {
            project_path = projectPath,
            expected_revision = 1,
            operations = new object[]
            {
                new
                {
                    tool = "add_part",
                    arguments = new { kind = "custom", name = "EmptyClosedLoop", require_closed_loop = true }
                }
            }
        });
        Assert.True(commitIsError);
        Assert.Equal("BATCH_ROLLED_BACK", commitPayload.GetProperty("errorCode").GetString());
        Assert.Equal(-1, commitPayload.GetProperty("failedStepIndex").GetInt32());
        Assert.Equal(diskSnapshot, File.ReadAllText(projectPath));

        var summary = CallToolSuccess(server, 4, "get_project_summary", new
        {
            project_path = projectPath
        });
        Assert.Equal(1L, summary.GetProperty("revision").GetInt64());
        Assert.Equal(0, summary.GetProperty("partCount").GetInt32());
    }

    [Fact]
    public void PathSecurity_SymlinkedAirfoilsSubdir_BlockedByExportFlow5Design()
    {
        var server = CreateServer();
        var projectPath = Path.Combine(_tempDir, "symlink_flow5.pdes.json");
        var outputDir = Path.Combine(_tempDir, "flow5_symlink_out");
        Directory.CreateDirectory(outputDir);
        var airfoilsLink = Path.Combine(outputDir, "airfoils");
        Directory.CreateSymbolicLink(airfoilsLink, _outsideDir);

        CallToolSuccess(server, 1, "create_project", new
        {
            project_path = projectPath,
            name = "SymlinkPlane"
        });
        var foilId = CallToolSuccess(server, 2, "generate_naca4_airfoil", new
        {
            project_path = projectPath,
            code = "2412"
        }).GetProperty("details").GetProperty("airfoilId").GetGuid();
        var wingId = CallToolSuccess(server, 3, "add_part", new
        {
            project_path = projectPath,
            kind = "main_wing",
            name = "MainWing"
        }).GetProperty("details").GetProperty("partId").GetGuid();
        CallToolSuccess(server, 4, "set_wing_analysis_params", new
        {
            project_path = projectPath,
            part_id = wingId,
            sections = new object[]
            {
                new { span_position_mm = 0.0, chord_mm = 160.0, x_offset_mm = 0.0, airfoil_id = foilId },
                new { span_position_mm = 400.0, chord_mm = 110.0, x_offset_mm = 20.0, airfoil_id = foilId }
            }
        });

        var (isError, payload) = CallToolRaw(server, 5, "export_flow5_design", new
        {
            project_path = projectPath,
            output_dir = outputDir
        });

        Assert.True(isError);
        Assert.Equal("PATH_ACCESS_DENIED", payload.GetProperty("errorCode").GetString());
        Assert.False(File.Exists(Path.Combine(outputDir, "design.yaml")));
        Assert.Empty(Directory.GetFiles(_outsideDir));
    }

    #endregion

    #region Helpers

    private static JsonElement CallToolSuccess(McpStdioServer server, int id, string toolName, object arguments)
    {
        var (isError, payload) = CallToolRaw(server, id, toolName, arguments);
        Assert.False(isError, string.Create(
            CultureInfo.InvariantCulture,
            $"Expected tool '{toolName}' (id={id}) to succeed, but failed with: {payload.GetRawText()}"));
        return payload;
    }

    private static (bool IsError, JsonElement Payload) CallToolRaw(
        McpStdioServer server,
        int id,
        string toolName,
        object arguments)
    {
        var requestJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name = toolName,
                arguments
            }
        });

        var responseLine = server.HandleJsonLine(requestJson);
        Assert.NotNull(responseLine);

        using var responseDoc = JsonDocument.Parse(responseLine!);
        var root = responseDoc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), $"Unexpected JSON-RPC error for '{toolName}': {responseLine}");
        return (ExtractIsError(root), ExtractToolPayload(root, out _).Clone());
    }

    private static bool ExtractIsError(JsonElement responseRoot) =>
        responseRoot.GetProperty("result").GetProperty("isError").GetBoolean();

    private static JsonElement ExtractToolPayload(JsonElement responseRoot, out bool isError)
    {
        var result = responseRoot.GetProperty("result");
        isError = result.GetProperty("isError").GetBoolean();
        var text = result.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.False(string.IsNullOrWhiteSpace(text));
        using var payloadDoc = JsonDocument.Parse(text!);
        return payloadDoc.RootElement.Clone();
    }

    #endregion
}
