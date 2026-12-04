#type vertex
#version 330 core
layout(location = 0) in vec2 aPosition;
layout(location = 1) in vec2 aTexCoord;
uniform mat4 uTransform;
out vec2 vTexCoord;
void main() { vTexCoord = aTexCoord; gl_Position = uTransform * vec4(aPosition, 0.0, 1.0); }
#type fragment
#version 330 core
in vec2 vTexCoord;
out vec4 oColor;

uniform sampler2D uDepth;
uniform mat4 uProjection;
uniform mat4 uInverseProjection;
uniform vec2 uResolution;
uniform float uRadius;
uniform float uBias;
uniform float uStrength;
uniform float uMaxDistance;
uniform int uSamples;
uniform vec3 uKernel[64];
vec3 positionFromDepth(vec2 uv, float depth)
{
    // Camera exposes symmetric perspective/orthographic projections. Their inverse
    // has only diagonal terms and the Z/W pair; avoid general mat4 work per tap.
    float ndcDepth = depth * 2.0 - 1.0;
    float w = uInverseProjection[2][3] * ndcDepth + uInverseProjection[3][3];
    return vec3((uv * 2.0 - 1.0) * vec2(uInverseProjection[0][0], uInverseProjection[1][1]),
        uInverseProjection[2][2] * ndcDepth + uInverseProjection[3][2]) / w;
}
vec3 position(vec2 uv) { return positionFromDepth(uv, texture(uDepth, uv).r); }
void main()
{
    vec2 uv = vTexCoord;
    float centerDepth = texture(uDepth, uv).r;
    if (centerDepth >= 0.999999) { oColor = vec4(1.0); return; }
    vec3 p = positionFromDepth(uv, centerDepth);
    if (-p.z >= uMaxDistance) { oColor = vec4(1.0); return; }
    vec2 texel = 1.0 / uResolution;
    vec3 left = p - position(uv - vec2(texel.x, 0));
    vec3 right = position(uv + vec2(texel.x, 0)) - p;
    vec3 down = p - position(uv - vec2(0, texel.y));
    vec3 up = position(uv + vec2(0, texel.y)) - p;
    // Select the neighbour on the same surface at silhouettes.
    vec3 dx = abs(left.z) < abs(right.z) ? left : right;
    vec3 dy = abs(down.z) < abs(up.z) ? down : up;
    vec3 n = cross(dx, dy);
    if (dot(n,n) < 1e-14) { oColor = vec4(1.0); return; }
    n = normalize(n);
    if (dot(n, -p) < 0.0) n = -n;
    vec3 tangent = normalize(cross(abs(n.z) < 0.999 ? vec3(0,0,1) : vec3(0,1,0), n));
    mat3 basis = mat3(tangent, cross(n, tangent), n);
    // Deterministic interleaved rotation avoids repeating six-ray patterns.
    float angle = 6.2831853 * fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    vec2 rotation = vec2(cos(angle), sin(angle));
    float blocked = 0.0;
    for (int i = 0; i < 64; ++i)
    {
        if (i >= uSamples) break;
        vec3 kernel = uKernel[i];
        vec3 direction = vec3(kernel.x * rotation.x - kernel.y * rotation.y,
            kernel.x * rotation.y + kernel.y * rotation.x, kernel.z);
        vec3 samplePosition = p + basis * direction * uRadius;
        float clipW = uProjection[2][3] * samplePosition.z + uProjection[3][3];
        if (clipW <= 0.0) continue;
        vec2 sampleUv = samplePosition.xy * vec2(uProjection[0][0], uProjection[1][1]) / clipW * 0.5 + 0.5;
        if (any(lessThanEqual(sampleUv, vec2(0))) || any(greaterThanEqual(sampleUv, vec2(1)))) continue;
        float sampleDepth = texture(uDepth, sampleUv).r;
        if (sampleDepth >= 0.999999) continue;
        vec3 surface = positionFromDepth(sampleUv, sampleDepth);
        float range = 1.0 - smoothstep(uRadius * 0.5, uRadius, length(surface - p));
        blocked += (surface.z >= samplePosition.z + uBias ? 1.0 : 0.0) * range;
    }
    float fade = 1.0 - smoothstep(uMaxDistance * 0.8, uMaxDistance, -p.z);
    float ao = clamp(1.0 - uStrength * blocked * fade / float(uSamples), 0.0, 1.0);
    oColor = vec4(ao, ao, ao, 1.0);
}
