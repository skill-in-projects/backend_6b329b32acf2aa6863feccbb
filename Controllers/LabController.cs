using Microsoft.AspNetCore.Mvc;
using Backend.Models;
using Backend.Services;

namespace Backend.Controllers;

[ApiController]
[Route("api/lab")]
public class LabController : ControllerBase
{
    private readonly FailureLabService _lab;

    public LabController(FailureLabService lab) => _lab = lab;

    // GET: api/lab
    [HttpGet]
    public async Task<ActionResult<LabState>> Get() => Ok(await _lab.GetStateAsync());

    // PUT: api/lab/switches
    [HttpPut("switches")]
    public async Task<IActionResult> SetSwitches([FromBody] BuildSwitches switches)
    {
        await _lab.SetSwitchesAsync(switches);
        return NoContent();
    }

    // POST: api/lab/scenarios/3/run
    [HttpPost("scenarios/{number:int}/run")]
    public async Task<ActionResult<LabResult>> RunScenario(int number)
    {
        if (!FailureLabService.Scenarios.Any(s => s.Number == number)) return NotFound();
        return Ok(await _lab.RunScenarioAsync(number));
    }
}
